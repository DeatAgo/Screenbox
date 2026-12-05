using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.Logging;
using Screenbox.Core.Contexts;
using Screenbox.Core.Factories;
using Screenbox.Core.Helpers;
using Screenbox.Core.MediaSources;
using Screenbox.Core.Messages;
using Screenbox.Core.Services;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.System;
using Windows.UI.Xaml.Media.Imaging;

namespace Screenbox.Core.ViewModels;

public sealed partial class HomePageViewModel : ObservableRecipient,
    IRecipient<QueueCurrentItemChangedMessage>
{
    public ObservableCollection<MediaViewModel> Recent => _recentContext.Recent;

    public SelectionViewModel Selection { get; }

    [ObservableProperty]
    public partial MediaViewModel? ContextMedia { get; set; }

    private readonly RecentContext _recentContext;
    private readonly MediaViewModelFactory _mediaFactory;
    private readonly IFilesService _filesService;
    private readonly ISourceMetadataService _sourceMetadataService;
    private readonly GeneralSettingsContext _generalSettings;
    private readonly IQueueService _queueService;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DispatcherQueueTimer _changeDebounceTimer;
    private readonly ILogger<HomePageViewModel> _logger;
    private readonly List<BitmapImage> _pinnedRecentThumbnails = new();

    public HomePageViewModel(
        RecentContext recentContext,
        SelectionViewModel selection,
        MediaViewModelFactory mediaFactory,
        IFilesService filesService,
        ISourceMetadataService sourceMetadataService,
        GeneralSettingsContext generalSettings,
        IQueueService queueService,
        ILogger<HomePageViewModel> logger)
    {
        Selection = selection;
        _recentContext = recentContext;
        _mediaFactory = mediaFactory;
        _filesService = filesService;
        _sourceMetadataService = sourceMetadataService;
        _generalSettings = generalSettings;
        _queueService = queueService;
        _logger = logger;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _changeDebounceTimer = _dispatcherQueue.CreateTimer();

        Selection.SetItemsSource(Recent);
        Selection.PropertyChanged += Selection_OnPropertyChanged;

        Messenger.Register<QueueCurrentItemChangedMessage>(this);
    }

    public void Receive(QueueCurrentItemChangedMessage message)
    {
        if (_generalSettings.ShowRecent)
        {
            MediaViewModel? currentMedia = message.Value;
            _changeDebounceTimer.Debounce(DebouncedAction, TimeSpan.FromMilliseconds(500));

            async void DebouncedAction()
            {
                await UpdateRecentMediaAsync(loadMediaDetails: true, activeMedia: currentMedia);

                // Only re-check if MRU hadn't recorded the new active track yet
                if (currentMedia != null &&
                    (Recent.Count == 0 || !string.Equals(Recent[0].Location, currentMedia.Location, StringComparison.OrdinalIgnoreCase)))
                {
                    await Task.Delay(700);
                    await UpdateRecentMediaAsync(loadMediaDetails: true, activeMedia: currentMedia);
                }
            }
        }
    }

    private async Task HydrateRecentThumbnailsAsync(IEnumerable<MediaViewModel> items)
    {
        var tasks = new List<Task>();
        foreach (var media in items)
        {
            if (!media.DetailsLoaded)
            {
                tasks.Add(SafeLoadDetailsAsync(media));
            }

            if (media.Thumbnail == null)
            {
                tasks.Add(SafeLoadThumbnailAsync(media));
            }
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks);
        }

        PinRecentThumbnails();
    }

    private void PinRecentThumbnails()
    {
        _pinnedRecentThumbnails.Clear();
        foreach (var media in Recent)
        {
            if (media.Thumbnail is { } thumbnail)
            {
                _pinnedRecentThumbnails.Add(thumbnail);
            }
        }
    }

    public async void OnLoaded()
    {
        await UpdateContentAsync();
    }

    private void Selection_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SelectionViewModel.IsAllSelected))
        {
            PlaySelectedCommand.NotifyCanExecuteChanged();
            PlaySelectedNextCommand.NotifyCanExecuteChanged();
            AddSelectedToQueueCommand.NotifyCanExecuteChanged();
            RemoveSelectedCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private void OpenUrl(Uri? url)
    {
        if (url == null) return;
        Messenger.Send(new PlayMediaMessage(_mediaFactory.Create(url)));
    }

    private async Task UpdateContentAsync()
    {
        // Update recent media
        if (_generalSettings.ShowRecent)
        {
            await UpdateRecentMediaAsync(loadMediaDetails: true);
        }
        else
        {
            lock (Recent)
            {
                Recent.Clear();
                _recentContext.PathToMruMappings.Clear();
                _recentContext.TokenToMediaMappings.Clear();
                _pinnedRecentThumbnails.Clear();
                _recentContext.IsLoaded = true;
            }
        }
    }

    [DynamicWindowsRuntimeCast(typeof(StorageFile))]
    private async Task UpdateRecentMediaAsync(bool loadMediaDetails, MediaViewModel? activeMedia = null)
    {
        // Assume UI Thread
        string[] tokens = StorageApplicationPermissions.MostRecentlyUsedList.Entries
            .OrderByDescending(x => x.Metadata)
            .Select(x => x.Token)
            .Where(t => !string.IsNullOrEmpty(t))
            .ToArray();

        if (tokens.Length == 0)
        {
            lock (Recent)
            {
                Recent.Clear();
                _recentContext.PathToMruMappings.Clear();
                _recentContext.TokenToMediaMappings.Clear();
                _pinnedRecentThumbnails.Clear();
                _recentContext.IsLoaded = true;
            }
            return;
        }

        // Index existing Recent items by file path so we never recreate an already-displayed MediaViewModel
        // even if Windows MRU rotates its token or _mediaFactory's weak cache was collected.
        var existingByLocation = new Dictionary<string, MediaViewModel>(StringComparer.OrdinalIgnoreCase);
        lock (Recent)
        {
            foreach (var existing in Recent)
            {
                if (!string.IsNullOrEmpty(existing.Location))
                {
                    existingByLocation.TryAdd(existing.Location, existing);
                }
            }
        }

        // Fast path: for tokens already known and cached in _recentContext, reuse existing MediaViewModel and StorageFile
        var fetchTasks = tokens.Select(async token =>
        {
            if (_recentContext.TokenToMediaMappings.TryGetValue(token, out var cachedMedia) &&
                cachedMedia.Source is IFileMediaSource { StorageFile: { } cachedFile })
            {
                return (Token: token, File: (StorageFile?)cachedFile, ShouldRemove: false, Media: (MediaViewModel?)cachedMedia);
            }

            var (file, shouldRemove) = await ConvertMruTokenToStorageFileAsync(token).ConfigureAwait(false);
            return (Token: token, File: file, ShouldRemove: shouldRemove, Media: (MediaViewModel?)null);
        });

        var results = await Task.WhenAll(fetchTasks).ConfigureAwait(true);

        var validPairs = new List<(string Token, StorageFile File, MediaViewModel Media)>();
        var tokensToRemove = new List<string>();

        foreach (var (token, file, shouldRemove, cachedMedia) in results)
        {
            if (file == null)
            {
                if (shouldRemove)
                {
                    tokensToRemove.Add(token);
                }
                continue;
            }

            // TODO: Add support for playing playlist file from home page
            if (file.IsSupportedPlaylist())
            {
                continue;
            }

            MediaViewModel media = cachedMedia
                ?? (!string.IsNullOrEmpty(file.Path) && existingByLocation.TryGetValue(file.Path, out var existingMedia)
                    ? existingMedia
                    : _mediaFactory.GetOrCreate(file));

            // Reuse already-decoded thumbnail from the active player item if available
            if (activeMedia != null &&
                string.Equals(media.Location, activeMedia.Location, StringComparison.OrdinalIgnoreCase) &&
                media.Thumbnail == null &&
                activeMedia.Thumbnail != null)
            {
                media.Thumbnail = activeMedia.Thumbnail;
            }

            validPairs.Add((token, file, media));
        }

        var targetList = validPairs.Select(p => p.Media).ToList();

        // Hydrate metadata and thumbnails BEFORE inserting into Recent so new items appear with cover art ready
        if (loadMediaDetails)
        {
            await HydrateRecentThumbnailsAsync(targetList);
        }

        lock (Recent)
        {
            // Update mappings for all valid pairs
            _recentContext.PathToMruMappings.Clear();
            _recentContext.TokenToMediaMappings.Clear();
            foreach (var (token, _, media) in validPairs)
            {
                _recentContext.PathToMruMappings[media.Location] = token;
                _recentContext.TokenToMediaMappings[token] = media;
            }

            // Sync the observable collection in-place
            Recent.SyncItems(targetList);
            _recentContext.IsLoaded = true;
        }

        PinRecentThumbnails();

        // Remove stale/inaccessible MRU tokens
        foreach (string token in tokensToRemove)
        {
            try
            {
                StorageApplicationPermissions.MostRecentlyUsedList.Remove(token);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Failed to remove stale MRU token '{Token}'.", token);
            }
        }
    }

    private async Task SafeLoadDetailsAsync(MediaViewModel media)
    {
        try
        {
            await media.LoadDetailsAsync(_sourceMetadataService);
        }
        catch (ArgumentException)
        {
            // Expected: the underlying StorageFile (e.g. from MRU) may be stale and
            // throw ArgumentException. Ignore silently — this is a known bad state.
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to load recent media details for file type '{FileType}'.", Path.GetExtension(media.Location));
        }
    }

    private async Task SafeLoadThumbnailAsync(MediaViewModel media)
    {
        try
        {
            await media.LoadThumbnailAsync();
        }
        catch (ArgumentException)
        {
            // Expected: the underlying StorageFile (e.g. from MRU) may be stale and
            // throw ArgumentException. Ignore silently — this is a known bad state.
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to load a thumbnail for file type '{FileType}'.", Path.GetExtension(media.Location));
        }
    }

    [RelayCommand]
    private void Play(MediaViewModel media)
    {
        if (media.IsMediaActive)
        {
            Messenger.Send(new TogglePlayPauseMessage(false));
        }
        else
        {
            Messenger.Send(new PlayMediaMessage(media, false));
        }
    }

    [RelayCommand]
    private void Remove(MediaViewModel media)
    {
        lock (Recent)
        {
            Recent.Remove(media);
            if (_recentContext.PathToMruMappings.Remove(media.Location, out var token))
            {
                _recentContext.TokenToMediaMappings.Remove(token);
                StorageApplicationPermissions.MostRecentlyUsedList.Remove(token);
            }
        }
    }

    [RelayCommand]
    private async Task OpenFolderAsync()
    {
        StorageFolder? folder = await _filesService.PickFolderAsync();
        if (folder == null) return;
        IReadOnlyList<IStorageItem> items = await _filesService.GetSupportedItems(folder).GetItemsAsync();
        IStorageFile[] files = items.OfType<IStorageFile>().ToArray();
        if (files.Length == 0) return;
        await Messenger.PlayFilesAsync(files, _queueService, _generalSettings.EnqueueAllFilesInFolder);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void PlaySelected()
    {
        var items = Selection.GetSelectedItems<MediaViewModel>().ToArray();
        if (items.Length > 0)
        {
            Messenger.SendQueueAndPlay(items[0], items, pauseIfExists: false);
        }

        Selection.DisableSelectionMode();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void PlaySelectedNext()
    {
        var items = Selection.GetSelectedItems<MediaViewModel>();
        items.Reverse();
        Messenger.SendPlayNext(items.ToArray());
        Selection.DisableSelectionMode();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void AddSelectedToQueue()
    {
        var items = Selection.GetSelectedItems<MediaViewModel>().ToArray();
        Messenger.SendAddToQueue(items);
        Selection.DisableSelectionMode();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void RemoveSelected()
    {
        var copy = Selection.GetSelectedItems<MediaViewModel>().ToArray();
        foreach (var item in copy)
        {
            Remove(item);
        }

        Selection.DisableSelectionMode();
    }

    private async Task<(StorageFile? File, bool ShouldRemove)> ConvertMruTokenToStorageFileAsync(string token)
    {
        try
        {
            var file = await StorageApplicationPermissions.MostRecentlyUsedList.GetFileAsync(token,
                AccessCacheOptions.SuppressAccessTimeUpdate);
            return (file, false);
        }
        catch (UnauthorizedAccessException)
        {
            return (null, true);
        }
        catch (System.IO.FileNotFoundException)
        {
            return (null, true);
        }
        catch (ArgumentException)
        {
            // Token may refer to a StorageFolder rather than a StorageFile; preserve it in MRU.
            return (null, false);
        }
        catch (InvalidOperationException)
        {
            return (null, false);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Failed to resolve MRU token '{Token}' to a file.", token);
            return (null, false);
        }
    }

    private bool HasSelection() => Selection.SelectedRanges.Count > 0;
}
