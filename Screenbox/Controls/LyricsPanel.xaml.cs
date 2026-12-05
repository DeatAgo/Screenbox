using System;
using System.ComponentModel;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using Screenbox.Core.Models;
using Screenbox.Core.ViewModels;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using WinRT;

namespace Screenbox.Controls;

public sealed partial class LyricsPanel : UserControl, INotifyPropertyChanged
{
    private static readonly TimeSpan ManualScrollResumeDelay = TimeSpan.FromSeconds(3.5);

    private readonly DispatcherQueueTimer _autoScrollResumeTimer;
    private LyricsViewModel _viewModel = new();
    private ScrollViewer? _scrollViewer;
    private bool _isUserScrolling;

    public event PropertyChangedEventHandler? PropertyChanged;

    public LyricsViewModel ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value)) return;
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _viewModel = value;
            _viewModel.PropertyChanged += ViewModel_PropertyChanged;
            UpdateEmptyStateVisibility();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ViewModel)));
        }
    }

    public LyricsPanel()
    {
        this.InitializeComponent();
        _autoScrollResumeTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _autoScrollResumeTimer.Interval = ManualScrollResumeDelay;
        _autoScrollResumeTimer.IsRepeating = false;
        _autoScrollResumeTimer.Tick += AutoScrollResumeTimer_Tick;

        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        LyricsListView.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnUserScrollInput), handledEventsToo: true);
        LyricsListView.Loaded += (_, _) => HookScrollViewer();
        UpdateEmptyStateVisibility();
    }

    private void HookScrollViewer()
    {
        if (_scrollViewer != null) return;
        _scrollViewer = FindDescendant<ScrollViewer>(LyricsListView);
        if (_scrollViewer == null) return;

        _scrollViewer.DirectManipulationStarted += (_, _) => PauseAutoScroll();
        _scrollViewer.AddHandler(PointerPressedEvent, new PointerEventHandler(OnScrollViewerPointerPressed), handledEventsToo: true);
        _scrollViewer.AddHandler(PointerMovedEvent, new PointerEventHandler(OnScrollViewerPointerMoved), handledEventsToo: true);
    }

    private void OnUserScrollInput(object sender, PointerRoutedEventArgs e)
    {
        PauseAutoScroll();
    }

    private void OnScrollViewerPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (FindAncestor<ScrollBar>(e.OriginalSource) != null)
        {
            PauseAutoScroll();
        }
    }

    private void OnScrollViewerPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.IsInContact && FindAncestor<ScrollBar>(e.OriginalSource) != null)
        {
            PauseAutoScroll();
        }
    }

    private void PauseAutoScroll()
    {
        _isUserScrolling = true;
        _autoScrollResumeTimer.Stop();
        _autoScrollResumeTimer.Start();
    }

    private async void AutoScrollResumeTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        _isUserScrolling = false;
        await ScrollToActiveLineAsync();
    }

    private async Task ScrollToActiveLineAsync()
    {
        HookScrollViewer();
        if (_isUserScrolling || ViewModel.ActiveLine == null) return;

        await LyricsListView.SmoothScrollIntoViewWithItemAsync(
            ViewModel.ActiveLine,
            ScrollItemPlacement.Center,
            disableAnimation: false,
            scrollIfVisible: true);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) return typed;
            var nested = FindDescendant<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    [DynamicWindowsRuntimeCast(typeof(DependencyObject))]
    private static T? FindAncestor<T>(object? node) where T : DependencyObject
    {
        DependencyObject? current = node as DependencyObject;
        while (current != null)
        {
            if (current is T typed) return typed;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private async void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(LyricsViewModel.ActiveLine):
                await ScrollToActiveLineAsync();
                break;
            case nameof(LyricsViewModel.HasLyrics):
            case nameof(LyricsViewModel.IsLoading):
                UpdateEmptyStateVisibility();
                break;
        }
    }

    private void UpdateEmptyStateVisibility()
    {
        EmptyStatePanel.Visibility = !ViewModel.HasLyrics && !ViewModel.IsLoading
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void LyricsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is LyricLine line && line.IsTimestamped)
        {
            _isUserScrolling = false;
            _autoScrollResumeTimer.Stop();
            ViewModel.SeekToLineCommand.Execute(line);
        }
    }
}

public sealed partial class ActiveLyricOpacityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        value is true ? 1.0 : 0.36;

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}

public sealed partial class ActiveLyricForegroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        string key = value is true ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush";
        return Application.Current.Resources[key];
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
