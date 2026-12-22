namespace CloudVault.Desktop.ViewModels;

using System.Collections.ObjectModel;
using CloudVault.Application.Services;
using CloudVault.Desktop.Models;
using CloudVault.Domain.Entities;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>
/// Manages active transfers, O(log N) keyset-paginated transfer history,
/// LRU page caching (8 pages), background prefetching, filtering, and deletion.
/// </summary>
public sealed partial class TransfersViewModel : ObservableObject
{
    private const int MaxLruCachedPages = 8;

    private readonly FileManagerService _files;
    private readonly Func<NavigationSection> _getSection;
    private readonly Func<bool> _isArabic;
    private readonly Action<string, string, string> _toast;
    private readonly Action<string, string> _showError;
    private readonly Action<string, string, Func<Task>> _requestConfirm;
    private readonly Action? _onCountsChanged;

    private readonly Dictionary<string, TransferPageResult> _lruCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _lruOrder = new();
    private readonly Dictionary<int, TransferCursor> _pageAfterCursors = new();
    private TransferCursor? _currentNextCursor;
    private TransferCursor? _currentPrevCursor;
    private string _activeFilterKey = "";
    private int _cacheEpoch;

    public TransfersViewModel(
        FileManagerService files,
        Func<NavigationSection> getSection,
        Func<bool> isArabic,
        Action<string, string, string> toast,
        Action<string, string> showError,
        Action<string, string, Func<Task>> requestConfirm,
        Action? onCountsChanged = null)
    {
        _files = files;
        _getSection = getSection;
        _isArabic = isArabic;
        _toast = toast;
        _showError = showError;
        _requestConfirm = requestConfirm;
        _onCountsChanged = onCountsChanged;
    }

    public int[] PageSizeChoices { get; } = [25, 50, 100, 200];

    public ObservableCollection<TransferEntry> ActiveUploads { get; } = [];
    public ObservableCollection<TransferEntry> ActiveDownloads { get; } = [];
    public ObservableCollection<TransferEntry> ActiveTransfersList { get; } = [];
    public ObservableCollection<TransferEntry> PagedUploadItems { get; } = [];
    public ObservableCollection<TransferEntry> PagedDownloadItems { get; } = [];
    public ObservableCollection<TransferEntry> PagedHistoryItems { get; } = [];
    public ObservableCollection<int> PageNumbers { get; } = [];

    [ObservableProperty] private int _pageSize = 100;
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private string _fileTypeFilter = "all";
    [ObservableProperty] private bool _viewAsGrid = true;
    [ObservableProperty] private int _currentPage = 1;
    [ObservableProperty] private int _totalPages = 1;
    [ObservableProperty] private int _totalFilteredCount;
    [ObservableProperty] private string _pageRangeLabel = "0 / 0";
    [ObservableProperty] private int _recentUploadsCount;
    [ObservableProperty] private int _totalDownloadsCount;

    public bool ViewAsList => !ViewAsGrid;
    public bool CanPrevPage => CurrentPage > 1;
    public bool CanNextPage => CurrentPage < TotalPages;
    public bool ShowPagination => TotalFilteredCount > PageSize || TotalPages > 1;

    public int ActiveUploadsCount => ActiveUploads.Count(t => t.IsActive);
    public int ActiveDownloadsCount => ActiveDownloads.Count(t => t.IsActive);
    public int TotalActiveTransfers => ActiveUploadsCount + ActiveDownloadsCount;
    public bool HasActiveTransfers => TotalActiveTransfers > 0;
    public string ActiveBadgeText => $"{TotalActiveTransfers} active";

    public bool IsTypeAll => FileTypeFilter == "all";
    public bool IsTypeText => FileTypeFilter == "text";
    public bool IsTypeImage => FileTypeFilter == "image";
    public bool IsTypeVideo => FileTypeFilter == "video";
    public bool IsTypeAudio => FileTypeFilter == "audio";
    public bool IsTypeArchive => FileTypeFilter == "archive";
    public bool IsTypeCode => FileTypeFilter == "code";

    partial void OnPageSizeChanged(int value)
    {
        if (value <= 0) return;
        InvalidateCache();
        CurrentPage = 1;
        _ = LoadPageAsync(resetCursors: true);
    }

    partial void OnSearchQueryChanged(string value)
    {
        CurrentPage = 1;
        _ = LoadPageAsync(resetCursors: true);
    }

    partial void OnFileTypeFilterChanged(string value)
    {
        CurrentPage = 1;
        NotifyFilterFlags();
        _ = LoadPageAsync(resetCursors: true);
    }

    partial void OnViewAsGridChanged(bool value) => OnPropertyChanged(nameof(ViewAsList));

    private void NotifyFilterFlags()
    {
        OnPropertyChanged(nameof(IsTypeAll));
        OnPropertyChanged(nameof(IsTypeText));
        OnPropertyChanged(nameof(IsTypeImage));
        OnPropertyChanged(nameof(IsTypeVideo));
        OnPropertyChanged(nameof(IsTypeAudio));
        OnPropertyChanged(nameof(IsTypeArchive));
        OnPropertyChanged(nameof(IsTypeCode));
    }

    [RelayCommand] public void SetTypeFilter(string typeKey) => FileTypeFilter = string.IsNullOrWhiteSpace(typeKey) ? "all" : typeKey;
    [RelayCommand] public void ClearSearch() { SearchQuery = ""; FileTypeFilter = "all"; }
    [RelayCommand] public void SetGridMode(bool asGrid) => ViewAsGrid = asGrid;

    [RelayCommand]
    public async Task PrevPageAsync()
    {
        if (CurrentPage > 1)
        {
            CurrentPage--;
            await LoadPageAsync(beforeCursor: _currentPrevCursor);
        }
    }

    [RelayCommand]
    public async Task NextPageAsync()
    {
        if (CurrentPage < TotalPages)
        {
            CurrentPage++;
            await LoadPageAsync(afterCursor: _currentNextCursor);
        }
    }

    [RelayCommand]
    public async Task GoToPageAsync(int page)
    {
        var target = Math.Clamp(page, 1, Math.Max(1, TotalPages));
        if (target == CurrentPage) return;
        CurrentPage = target;
        if (target == 1)
            await LoadPageAsync(resetCursors: false);
        else if (_pageAfterCursors.TryGetValue(target - 1, out var anchor))
            await LoadPageAsync(afterCursor: anchor);
        else
            await LoadPageAsync(offsetOverride: (target - 1) * PageSize);
    }

    public void InvalidateCache()
    {
        _cacheEpoch++;
        _lruCache.Clear();
        _lruOrder.Clear();
        _pageAfterCursors.Clear();
        _currentNextCursor = null;
        _currentPrevCursor = null;
    }

    public string CurrentDirectionFilter => _getSection() switch
    {
        NavigationSection.Uploads => "upload",
        NavigationSection.Downloads => "download",
        _ => "all"
    };

    public async Task LoadPageAsync(
        bool resetCursors = false,
        TransferCursor? afterCursor = null,
        TransferCursor? beforeCursor = null,
        int? offsetOverride = null)
    {
        var section = _getSection();
        var dir = CurrentDirectionFilter;
        var cat = string.IsNullOrWhiteSpace(FileTypeFilter) ? "all" : FileTypeFilter;
        var q = (SearchQuery ?? "").Trim();
        var filterKey = $"{_cacheEpoch}|{dir}|{cat}|{q}|ps{PageSize}";

        if (resetCursors || !string.Equals(_activeFilterKey, filterKey, StringComparison.Ordinal))
        {
            _activeFilterKey = filterKey;
            _pageAfterCursors.Clear();
            if (resetCursors) CurrentPage = 1;
        }

        var cacheKey = $"{filterKey}|p{CurrentPage}";
        TransferPageResult? pageResult;

        if (_lruCache.TryGetValue(cacheKey, out var cached))
        {
            _lruOrder.Remove(cacheKey);
            _lruOrder.AddFirst(cacheKey);
            pageResult = cached;
        }
        else
        {
            var req = new TransferPageRequest(
                Direction: dir == "all" ? null : dir,
                FileCategory: cat == "all" ? null : cat,
                SearchQuery: string.IsNullOrWhiteSpace(q) ? null : q,
                PageSize: PageSize,
                AfterCursor: afterCursor,
                BeforeCursor: beforeCursor,
                OffsetOverride: offsetOverride,
                IncludeTotalCount: true);

            var res = await _files.QueryTransferHistoryPageAsync(req);
            if (!res.IsSuccess || res.Value is null) return;
            pageResult = res.Value;
            PutLruPage(cacheKey, pageResult);
        }

        if (pageResult.NextCursor is not null)
            _pageAfterCursors[CurrentPage] = pageResult.NextCursor;

        _currentNextCursor = pageResult.NextCursor;
        _currentPrevCursor = pageResult.PreviousCursor;

        TotalFilteredCount = pageResult.TotalCount;
        TotalPages = Math.Max(1, (int)Math.Ceiling(pageResult.TotalCount / (double)PageSize));
        if (CurrentPage > TotalPages) CurrentPage = TotalPages;

        var mapped = pageResult.Items.Select(MapTransferEntry).ToList();

        PagedUploadItems.Clear();
        PagedDownloadItems.Clear();
        PagedHistoryItems.Clear();

        if (section == NavigationSection.Uploads)
            foreach (var m in mapped) PagedUploadItems.Add(m);
        else if (section == NavigationSection.Downloads)
            foreach (var m in mapped) PagedDownloadItems.Add(m);
        else
            foreach (var m in mapped) PagedHistoryItems.Add(m);

        PageNumbers.Clear();
        var startPage = Math.Max(1, CurrentPage - 3);
        var endPage = Math.Min(TotalPages, startPage + 6);
        for (var p = startPage; p <= endPage; p++) PageNumbers.Add(p);

        if (pageResult.TotalCount == 0 || (CurrentPage == 1 && mapped.Count == 0))
        {
            PageRangeLabel = "0 / 0";
        }
        else
        {
            var from = (CurrentPage - 1) * PageSize + 1;
            var to = Math.Min(from + mapped.Count - 1, pageResult.TotalCount);
            PageRangeLabel = $"{from}–{to} / {pageResult.TotalCount}";
        }

        OnPropertyChanged(nameof(CanPrevPage));
        OnPropertyChanged(nameof(CanNextPage));
        OnPropertyChanged(nameof(ShowPagination));
        NotifyCounts();

        // Prefetch adjacent next page in background for instant navigation
        var nextKey = $"{filterKey}|p{CurrentPage + 1}";
        if (pageResult.HasNextPage && pageResult.NextCursor is { } nc && !_lruCache.ContainsKey(nextKey))
        {
            var capturedEpoch = _cacheEpoch;
            var capturedFilter = filterKey;
            var capturedNextPage = CurrentPage + 1;
            _ = Task.Run(async () =>
            {
                var pre = await _files.QueryTransferHistoryPageAsync(new TransferPageRequest(
                    Direction: dir == "all" ? null : dir,
                    FileCategory: cat == "all" ? null : cat,
                    SearchQuery: string.IsNullOrWhiteSpace(q) ? null : q,
                    PageSize: PageSize,
                    AfterCursor: nc,
                    IncludeTotalCount: false));
                if (pre.IsSuccess && pre.Value is not null && _cacheEpoch == capturedEpoch)
                {
                    var normalized = pre.Value with { TotalCount = pageResult.TotalCount };
                    var disp = System.Windows.Application.Current?.Dispatcher;
                    if (disp is not null)
                    {
                        disp.Invoke(() =>
                        {
                            if (_cacheEpoch == capturedEpoch && _activeFilterKey == capturedFilter)
                            {
                                PutLruPage(nextKey, normalized);
                                if (normalized.NextCursor is not null)
                                    _pageAfterCursors[capturedNextPage] = normalized.NextCursor;
                            }
                        });
                    }
                }
            });
        }
    }

    public async Task RefreshCountsAndCurrentPageAsync()
    {
        var upRes = await _files.QueryTransferHistoryPageAsync(new TransferPageRequest(Direction: "upload", PageSize: 1, IncludeTotalCount: true));
        if (upRes.IsSuccess && upRes.Value is not null) RecentUploadsCount = upRes.Value.TotalCount;

        var dlRes = await _files.QueryTransferHistoryPageAsync(new TransferPageRequest(Direction: "download", PageSize: 1, IncludeTotalCount: true));
        if (dlRes.IsSuccess && dlRes.Value is not null) TotalDownloadsCount = dlRes.Value.TotalCount;

        InvalidateCache();
        await LoadPageAsync(resetCursors: true);
    }

    [RelayCommand]
    public async Task DeleteHistoryEntryAsync(TransferEntry? entry)
    {
        if (entry is null) return;
        var res = await _files.DeleteTransferHistoryItemAsync(entry.Id);
        if (!res.IsSuccess)
        {
            _showError(_isArabic() ? "تعذّر الحذف" : "Delete Failed", res.Error?.Message ?? "Could not delete history entry.");
            return;
        }
        await RefreshCountsAndCurrentPageAsync();
        _toast(_isArabic() ? "تم حذف السجل" : "Entry Removed", entry.FileName, "info");
    }

    [RelayCommand]
    public Task ClearHistoryAsync()
    {
        var section = _getSection();
        var direction = section switch
        {
            NavigationSection.Uploads => "upload",
            NavigationSection.Downloads => "download",
            _ => (string?)null
        };
        var title = direction switch
        {
            "upload" => _isArabic() ? "مسح سجل الرفع؟" : "Clear Upload History?",
            "download" => _isArabic() ? "مسح سجل التحميلات؟" : "Clear Download History?",
            _ => _isArabic() ? "مسح سجل النقل؟" : "Clear Transfer History?"
        };
        var desc = _isArabic()
            ? "سيتم حذف سجلات النقل المكتملة/الفاشلة من قاعدة البيانات المحلية فقط. لن تُحذف ملفاتك."
            : "Completed and failed transfer records will be removed from local history. Your files stay safe.";

        _requestConfirm(title, desc, async () =>
        {
            var res = await _files.ClearTransferHistoryAsync(direction);
            if (!res.IsSuccess)
            {
                _showError(_isArabic() ? "تعذّر المسح" : "Clear Failed", res.Error?.Message ?? "Could not clear transfer history.");
                return;
            }
            await RefreshCountsAndCurrentPageAsync();
            _toast(_isArabic() ? "تم مسح السجل" : "History Cleared", title.TrimEnd('؟', '?'), "info");
        });
        return Task.CompletedTask;
    }

    public void NotifyCounts()
    {
        OnPropertyChanged(nameof(ActiveUploadsCount));
        OnPropertyChanged(nameof(ActiveDownloadsCount));
        OnPropertyChanged(nameof(TotalActiveTransfers));
        OnPropertyChanged(nameof(HasActiveTransfers));
        OnPropertyChanged(nameof(ActiveBadgeText));
        _onCountsChanged?.Invoke();
    }

    public void Reset()
    {
        InvalidateCache();
        ActiveUploads.Clear();
        ActiveDownloads.Clear();
        ActiveTransfersList.Clear();
        PagedUploadItems.Clear();
        PagedDownloadItems.Clear();
        PagedHistoryItems.Clear();
        PageNumbers.Clear();
        RecentUploadsCount = 0;
        TotalDownloadsCount = 0;
        TotalFilteredCount = 0;
        CurrentPage = 1;
        TotalPages = 1;
        PageRangeLabel = "0 / 0";
    }

    private void PutLruPage(string key, TransferPageResult page)
    {
        if (_lruCache.ContainsKey(key))
        {
            _lruOrder.Remove(key);
        }
        else if (_lruOrder.Count >= MaxLruCachedPages && _lruOrder.Last is { } oldest)
        {
            _lruCache.Remove(oldest.Value);
            _lruOrder.RemoveLast();
        }
        _lruCache[key] = page;
        _lruOrder.AddFirst(key);
    }

    public int CachedPageCount => _lruCache.Count;

    public static TransferEntry MapTransferEntry(TransferHistoryItem h)
    {
        var direction = h.Direction.Equals("download", StringComparison.OrdinalIgnoreCase)
            ? TransferDirection.Download
            : TransferDirection.Upload;
        var status = h.Status.ToLowerInvariant() switch
        {
            "completed" => TransferStatus.Completed,
            "failed" => TransferStatus.Failed,
            "canceled" or "cancelled" => TransferStatus.Canceled,
            "interrupted" => TransferStatus.Failed,
            "paused" => TransferStatus.Paused,
            _ => TransferStatus.Completed
        };
        return new TransferEntry
        {
            Id = h.Id,
            Direction = direction,
            FileName = h.FileName,
            TargetFolderPath = h.FolderPath,
            TotalBytes = h.TotalBytes,
            TransferredBytes = status == TransferStatus.Completed ? h.TotalBytes : h.TransferredBytes,
            Status = status,
            ErrorMessage = h.ErrorMessage,
            StartedAt = h.StartedAt,
            EtaLabel = h.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        };
    }
}
