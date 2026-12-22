namespace CloudVault.Desktop.ViewModels;

using System.Collections.ObjectModel;
using System.Windows;
using CloudVault.Application.Services;
using CloudVault.Desktop.Models;
using CloudVault.Desktop.Services;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>
/// Manages Finder-inspired file browsing state, folder navigation stacks, breadcrumbs,
/// sorting, filtering, Trash, sharing grants, Smart Share streaming links, and HTTPS tunnel.
/// </summary>
public sealed partial class ExplorerViewModel : ObservableObject
{
    private readonly FileManagerService _files;
    private readonly ISmartShareService _smartShare;
    private readonly PreferencesService _prefs;
    private readonly Func<NavigationSection> _getSection;
    private readonly Func<bool> _isArabic;
    private readonly Action<string> _setStatus;
    private readonly Action<string, string, string> _toast;
    private readonly Action<string, string> _showError;
    private readonly Action _onVisibleChanged;

    private readonly List<string> _backStack = [];
    private readonly List<string> _forwardStack = [];
    private readonly Dictionary<InternalFileId, CancellationTokenSource> _pendingShareCts = [];

    public ExplorerViewModel(
        FileManagerService files,
        ISmartShareService smartShare,
        PreferencesService prefs,
        Func<NavigationSection> getSection,
        Func<bool> isArabic,
        Action<string> setStatus,
        Action<string, string, string> toast,
        Action<string, string> showError,
        Action onVisibleChanged)
    {
        _files = files;
        _smartShare = smartShare;
        _prefs = prefs;
        _getSection = getSection;
        _isArabic = isArabic;
        _setStatus = setStatus;
        _toast = toast;
        _showError = showError;
        _onVisibleChanged = onVisibleChanged;

        _viewMode = _prefs.Current.ViewMode;
        _sortField = _prefs.Current.SortField;
        _sortDescending = _prefs.Current.SortDescending;
    }

    public List<CloudFileItem> AllFiles { get; } = [];
    public ObservableCollection<ExplorerItem> VisibleItems { get; } = [];
    public ObservableCollection<ExplorerItem> RecentFiles { get; } = [];
    public ObservableCollection<BreadcrumbSegment> Breadcrumbs { get; } = [];
    public ObservableCollection<DeletedSessionItem> TrashItems { get; } = [];
    public ObservableCollection<FileShareGrant> SelectedFileShares { get; } = [];
    public ObservableCollection<string> AvailableFolders { get; } = ["/"];
    public ObservableCollection<SmartShareLinkInfo> ActiveSmartShares { get; } = [];
    public ObservableCollection<SmartShareLinkInfo> FilteredActiveSmartShares { get; } = [];
    public ObservableCollection<ExplorerItem> ShareableVaultFiles { get; } = [];
    public ObservableCollection<ExplorerItem> PagedShareableVaultFiles { get; } = [];
    public ObservableCollection<int> SharedPageNumbers { get; } = [];
    public int[] SharedPageSizeChoices { get; } = [25, 50, 100, 200];

    [ObservableProperty] private string _currentFolderPath = "/";
    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private string _fileTypeFilter = "all";
    [ObservableProperty] private string _sharedSearchQuery = "";
    [ObservableProperty] private int _sharedPageSize = 100;
    [ObservableProperty] private int _sharedCurrentPage = 1;
    [ObservableProperty] private int _sharedTotalPages = 1;
    [ObservableProperty] private int _sharedTotalFilteredCount;
    [ObservableProperty] private string _sharedPageRangeLabel = "0 / 0";
    [ObservableProperty] private bool _isShareBusy;
    [ObservableProperty] private ExplorerViewMode _viewMode;
    [ObservableProperty] private FileSortField _sortField;
    [ObservableProperty] private bool _sortDescending;
    [ObservableProperty] private ExplorerItem? _selectedItem;
    [ObservableProperty] private ExplorerItem? _selectedSharedItem;
    [ObservableProperty] private bool _smartShareAllowDownload;
    [ObservableProperty] private int _smartShareDurationMinutes = 60;
    [ObservableProperty] private string _lastSmartShareUrl = "";
    [ObservableProperty] private bool _isPublicTunnelActive;
    [ObservableProperty] private bool _isPublicTunnelBusy;
    [ObservableProperty] private string _publicTunnelStatusText = "";
    [ObservableProperty] private string _moveTargetFolder = "/";

    public bool CanNavigateBack => _backStack.Count > 0;
    public bool CanNavigateForward => _forwardStack.Count > 0;
    public int TotalFilesCount => AllFiles.Count;
    public int FavoritesCount => AllFiles.Count(f => f.IsFavorite);
    public bool HasActiveSmartShares => ActiveSmartShares.Count > 0;
    public bool HasFilteredActiveSmartShares => FilteredActiveSmartShares.Count > 0;
    public bool ShowNoActiveSharesBanner => FilteredActiveSmartShares.Count == 0;
    public bool HasShareableVaultFiles => PagedShareableVaultFiles.Count > 0;
    public bool SharedCanPrevPage => SharedCurrentPage > 1;
    public bool SharedCanNextPage => SharedCurrentPage < SharedTotalPages;
    public bool ShowSharedPagination => SharedTotalFilteredCount > 0;
    public bool IsListView => ViewMode == ExplorerViewMode.List;
    public bool IsGridView => ViewMode == ExplorerViewMode.Grid;

    public bool IsTypeAll => FileTypeFilter == "all";
    public bool IsTypeText => FileTypeFilter == "text";
    public bool IsTypeImage => FileTypeFilter == "image";
    public bool IsTypeVideo => FileTypeFilter == "video";
    public bool IsTypeAudio => FileTypeFilter == "audio";
    public bool IsTypeArchive => FileTypeFilter == "archive";
    public bool IsTypeCode => FileTypeFilter == "code";

    partial void OnSearchQueryChanged(string value) { SharedCurrentPage = 1; RebuildVisibleItems(); RebuildSharedView(); }
    partial void OnFileTypeFilterChanged(string value) { NotifyFilterFlags(); SharedCurrentPage = 1; RebuildVisibleItems(); RebuildSharedView(); }
    partial void OnSharedSearchQueryChanged(string value) { SharedCurrentPage = 1; RebuildSharedView(); }
    partial void OnSharedPageSizeChanged(int value) { if (value <= 0) return; SharedCurrentPage = 1; RebuildSharedView(); }
    partial void OnSortFieldChanged(FileSortField value) { _prefs.Current.SortField = value; _prefs.Save(); RebuildVisibleItems(); RebuildSharedView(); }
    partial void OnSortDescendingChanged(bool value) { _prefs.Current.SortDescending = value; _prefs.Save(); RebuildVisibleItems(); RebuildSharedView(); }
    partial void OnViewModeChanged(ExplorerViewMode value)
    {
        _prefs.Current.ViewMode = value;
        _prefs.Save();
        OnPropertyChanged(nameof(IsListView));
        OnPropertyChanged(nameof(IsGridView));
    }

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

    public void PushFolderNavigation(string path)
    {
        if (!string.Equals(CurrentFolderPath, path, StringComparison.Ordinal))
        {
            _backStack.Add(CurrentFolderPath);
            _forwardStack.Clear();
        }
        CurrentFolderPath = path;
        NotifyHistoryFlags();
    }

    public bool StepBack()
    {
        if (_backStack.Count == 0) return false;
        var prev = _backStack[^1];
        _backStack.RemoveAt(_backStack.Count - 1);
        _forwardStack.Add(CurrentFolderPath);
        CurrentFolderPath = prev;
        NotifyHistoryFlags();
        return true;
    }

    public bool StepForward()
    {
        if (_forwardStack.Count == 0) return false;
        var next = _forwardStack[^1];
        _forwardStack.RemoveAt(_forwardStack.Count - 1);
        _backStack.Add(CurrentFolderPath);
        CurrentFolderPath = next;
        NotifyHistoryFlags();
        return true;
    }

    public void NotifyHistoryFlags()
    {
        OnPropertyChanged(nameof(CanNavigateBack));
        OnPropertyChanged(nameof(CanNavigateForward));
    }

    public void RebuildBreadcrumbs()
    {
        Breadcrumbs.Clear();
        if (CurrentFolderPath == "/")
        {
            Breadcrumbs.Add(new BreadcrumbSegment("Home", "/", true));
            return;
        }
        Breadcrumbs.Add(new BreadcrumbSegment("Home", "/", false));
        var parts = CurrentFolderPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var built = "";
        for (var i = 0; i < parts.Length; i++)
        {
            built += "/" + parts[i];
            Breadcrumbs.Add(new BreadcrumbSegment(parts[i], built, i == parts.Length - 1));
        }
    }

    public void RebuildVisibleItems()
    {
        VisibleItems.Clear();
        var section = _getSection();
        IEnumerable<CloudFileItem> src = AllFiles;
        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            src = src.Where(f => f.Name.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase));
        }
        else if (section == NavigationSection.MyFiles)
        {
            src = src.Where(f => string.Equals(f.FolderPath, CurrentFolderPath, StringComparison.OrdinalIgnoreCase));
            foreach (var folder in AvailableFolders.Where(f => f != "/" && GetParentPath(f) == CurrentFolderPath).OrderBy(f => f))
            {
                VisibleItems.Add(new ExplorerItem
                {
                    IsFolder = true,
                    Name = folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Last(),
                    FolderPath = CurrentFolderPath,
                    FullPath = folder
                });
            }
        }
        else if (section == NavigationSection.Favorites)
        {
            src = src.Where(f => f.IsFavorite);
        }
        else if (section == NavigationSection.SharedWithMe)
        {
            src = [];
        }

        if (!string.IsNullOrWhiteSpace(FileTypeFilter) && !FileTypeFilter.Equals("all", StringComparison.OrdinalIgnoreCase))
            src = src.Where(f => FileCategoryClassifier.Classify(f.Name).Equals(FileTypeFilter, StringComparison.OrdinalIgnoreCase));

        src = (SortField, SortDescending) switch
        {
            (FileSortField.Name, true) => src.OrderByDescending(f => f.Name),
            (FileSortField.Name, false) => src.OrderBy(f => f.Name),
            (FileSortField.Size, true) => src.OrderByDescending(f => f.SizeBytes),
            (FileSortField.Size, false) => src.OrderBy(f => f.SizeBytes),
            (FileSortField.Type, true) => src.OrderByDescending(f => f.MimeType),
            (FileSortField.Type, false) => src.OrderBy(f => f.MimeType),
            (_, true) => src.OrderByDescending(f => f.UpdatedAt),
            _ => src.OrderBy(f => f.UpdatedAt)
        };

        foreach (var f in src) VisibleItems.Add(MapFileItem(f));
        OnPropertyChanged(nameof(TotalFilesCount));
        OnPropertyChanged(nameof(FavoritesCount));
        _onVisibleChanged();
    }

    public void RebuildRecent()
    {
        RecentFiles.Clear();
        ShareableVaultFiles.Clear();
        foreach (var f in AllFiles.OrderByDescending(x => x.UpdatedAt))
        {
            var mapped = MapFileItem(f);
            if (RecentFiles.Count < 8) RecentFiles.Add(mapped);
            ShareableVaultFiles.Add(mapped);
        }
        RebuildSharedView();
    }

    public void RebuildSharedView()
    {
        var q = (SharedSearchQuery ?? "").Trim();
        var topQ = (SearchQuery ?? "").Trim();
        var cat = FileTypeFilter;

        FilteredActiveSmartShares.Clear();
        IEnumerable<SmartShareLinkInfo> activeSrc = ActiveSmartShares;
        if (!string.IsNullOrWhiteSpace(q))
            activeSrc = activeSrc.Where(s => s.FileName.Contains(q, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(topQ))
            activeSrc = activeSrc.Where(s => s.FileName.Contains(topQ, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(cat) && !cat.Equals("all", StringComparison.OrdinalIgnoreCase))
            activeSrc = activeSrc.Where(s => FileCategoryClassifier.Classify(s.FileName).Equals(cat, StringComparison.OrdinalIgnoreCase));
        activeSrc = (SortField, SortDescending) switch
        {
            (FileSortField.Name, true) => activeSrc.OrderByDescending(s => s.FileName, StringComparer.OrdinalIgnoreCase),
            (FileSortField.Name, false) => activeSrc.OrderBy(s => s.FileName, StringComparer.OrdinalIgnoreCase),
            (FileSortField.Size, true) => activeSrc.OrderByDescending(s => s.SizeBytes),
            (FileSortField.Size, false) => activeSrc.OrderBy(s => s.SizeBytes),
            (FileSortField.Type, true) => activeSrc.OrderByDescending(s => s.MimeType, StringComparer.OrdinalIgnoreCase),
            (FileSortField.Type, false) => activeSrc.OrderBy(s => s.MimeType, StringComparer.OrdinalIgnoreCase),
            (_, true) => activeSrc.OrderByDescending(s => s.CreatedAt),
            _ => activeSrc.OrderBy(s => s.CreatedAt)
        };
        foreach (var s in activeSrc) FilteredActiveSmartShares.Add(s);

        IEnumerable<ExplorerItem> vaultSrc = ShareableVaultFiles;
        if (!string.IsNullOrWhiteSpace(q))
            vaultSrc = vaultSrc.Where(f => f.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(topQ))
            vaultSrc = vaultSrc.Where(f => f.Name.Contains(topQ, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(cat) && !cat.Equals("all", StringComparison.OrdinalIgnoreCase))
            vaultSrc = vaultSrc.Where(f => FileCategoryClassifier.Classify(f.Name).Equals(cat, StringComparison.OrdinalIgnoreCase));
        vaultSrc = (SortField, SortDescending) switch
        {
            (FileSortField.Name, true) => vaultSrc.OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase),
            (FileSortField.Name, false) => vaultSrc.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase),
            (FileSortField.Size, true) => vaultSrc.OrderByDescending(f => f.SizeBytes),
            (FileSortField.Size, false) => vaultSrc.OrderBy(f => f.SizeBytes),
            (FileSortField.Type, true) => vaultSrc.OrderByDescending(f => f.MimeType, StringComparer.OrdinalIgnoreCase),
            (FileSortField.Type, false) => vaultSrc.OrderBy(f => f.MimeType, StringComparer.OrdinalIgnoreCase),
            (_, true) => vaultSrc.OrderByDescending(f => f.UpdatedAt),
            _ => vaultSrc.OrderBy(f => f.UpdatedAt)
        };

        var filteredList = vaultSrc.ToList();
        var pageSize = Math.Max(1, SharedPageSize);
        SharedTotalFilteredCount = filteredList.Count;
        SharedTotalPages = Math.Max(1, (int)Math.Ceiling(SharedTotalFilteredCount / (double)pageSize));
        if (SharedCurrentPage > SharedTotalPages) SharedCurrentPage = SharedTotalPages;
        if (SharedCurrentPage < 1) SharedCurrentPage = 1;

        var skip = (SharedCurrentPage - 1) * pageSize;
        var pageItems = filteredList.Skip(skip).Take(pageSize).ToList();

        PagedShareableVaultFiles.Clear();
        foreach (var item in pageItems) PagedShareableVaultFiles.Add(item);

        var currentSharedId = SelectedSharedItem?.FileId;
        SelectedSharedItem = currentSharedId.HasValue
            ? PagedShareableVaultFiles.FirstOrDefault(x => x.FileId == currentSharedId) ?? PagedShareableVaultFiles.FirstOrDefault()
            : PagedShareableVaultFiles.FirstOrDefault();
        foreach (var item in PagedShareableVaultFiles)
        {
            item.IsSelected = SelectedSharedItem?.FileId == item.FileId;
            item.IsSharePending = item.FileId.HasValue && _pendingShareCts.ContainsKey(item.FileId.Value);
        }

        SharedPageNumbers.Clear();
        var startPage = Math.Max(1, SharedCurrentPage - 3);
        var endPage = Math.Min(SharedTotalPages, startPage + 6);
        for (var p = startPage; p <= endPage; p++) SharedPageNumbers.Add(p);

        SharedPageRangeLabel = SharedTotalFilteredCount == 0 || pageItems.Count == 0
            ? "0 / 0"
            : $"{skip + 1}–{skip + pageItems.Count} / {SharedTotalFilteredCount}";

        OnPropertyChanged(nameof(SharedCanPrevPage));
        OnPropertyChanged(nameof(SharedCanNextPage));
        OnPropertyChanged(nameof(ShowSharedPagination));
        OnPropertyChanged(nameof(HasActiveSmartShares));
        OnPropertyChanged(nameof(HasFilteredActiveSmartShares));
        OnPropertyChanged(nameof(ShowNoActiveSharesBanner));
        OnPropertyChanged(nameof(HasShareableVaultFiles));
    }

    partial void OnSelectedSharedItemChanged(ExplorerItem? value)
    {
        foreach (var item in PagedShareableVaultFiles)
            item.IsSelected = value is not null && item.FileId == value.FileId;
    }

    [RelayCommand] public void SelectSharedItem(ExplorerItem? item) => SelectedSharedItem = item;
    [RelayCommand] public void ClearSharedSearch() => SharedSearchQuery = "";
    [RelayCommand] public void SharedPrevPage() { if (SharedCurrentPage > 1) { SharedCurrentPage--; RebuildSharedView(); } }
    [RelayCommand] public void SharedNextPage() { if (SharedCurrentPage < SharedTotalPages) { SharedCurrentPage++; RebuildSharedView(); } }
    [RelayCommand] public void SharedGoToPage(int page) { SharedCurrentPage = Math.Clamp(page, 1, Math.Max(1, SharedTotalPages)); RebuildSharedView(); }

    public void RefreshActiveSmartShares()
    {
        ActiveSmartShares.Clear();
        foreach (var s in _smartShare.GetActiveShares()) ActiveSmartShares.Add(s);

        IsPublicTunnelActive = _smartShare.IsPublicTunnelRunning;
        PublicTunnelStatusText = IsPublicTunnelActive
            ? (_isArabic()
                ? $"رابط عام نشط عبر HTTPS: {_smartShare.PublicTunnelBaseUrl}"
                : $"Public HTTPS tunnel active: {_smartShare.PublicTunnelBaseUrl}")
            : (_isArabic()
                ? "محلي فقط (LAN) — فعّل الرابط العام لمشاركة الروابط مع أي شخص على الإنترنت بدون سيرفر."
                : "Local LAN only — enable Public HTTPS Link to share with anyone over the internet.");

        RebuildSharedView();
    }

    [RelayCommand]
    public async Task TogglePublicTunnelAsync()
    {
        if (IsPublicTunnelBusy) return;

        if (_smartShare.IsPublicTunnelRunning)
        {
            _smartShare.StopPublicTunnel();
            RefreshActiveSmartShares();
            _toast(_isArabic() ? "تم إيقاف الرابط العام" : "Public Link Stopped",
                _isArabic() ? "الروابط الآن متاحة داخل الشبكة المحلية فقط." : "Share links are now local LAN only.", "info");
            return;
        }

        IsPublicTunnelBusy = true;
        PublicTunnelStatusText = _isArabic()
            ? "جارٍ تجهيز وتشغيل الرابط العام المشفّر (HTTPS)…"
            : "Starting secure public HTTPS tunnel…";
        try
        {
            var progress = new Progress<string>(msg => PublicTunnelStatusText = msg);
            var res = await _smartShare.StartPublicTunnelAsync(progress);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.Value))
            {
                RefreshActiveSmartShares();
                _showError(_isArabic() ? "تعذّر تفعيل الرابط العام" : "Public Tunnel Error",
                    res.Error?.Message ?? "Could not start public HTTPS tunnel.");
                return;
            }

            RefreshActiveSmartShares();
            _toast(_isArabic() ? "الرابط العام جاهز (HTTPS)" : "Public HTTPS Link Active", res.Value, "success");
        }
        finally
        {
            IsPublicTunnelBusy = false;
        }
    }

    [RelayCommand]
    public Task CreateSmartShareLinkAsync(ExplorerItem? item)
        => CreateOrReuseShareAsync(item, modeOverride: null, openInBrowserAfter: false);

    [RelayCommand]
    public Task StreamMediaNowAsync(ExplorerItem? item)
    {
        var target = item ?? SelectedItem;
        if (target is null || target.IsFolder || target.FileId is null) return Task.CompletedTask;

        var existing = _smartShare.GetActiveShares().FirstOrDefault(s => s.FileId == target.FileId.Value);
        if (existing is not null)
        {
            OpenSmartShareInBrowser(existing);
            return Task.CompletedTask;
        }

        return CreateOrReuseShareAsync(target, modeOverride: SmartShareMode.PreviewOnly, openInBrowserAfter: true);
    }

    private async Task CreateOrReuseShareAsync(ExplorerItem? item, SmartShareMode? modeOverride, bool openInBrowserAfter)
    {
        var target = item ?? SelectedItem;
        if (target is null || target.IsFolder || target.FileId is null) return;

        var fileId = target.FileId.Value;
        var mode = modeOverride ?? (SmartShareAllowDownload ? SmartShareMode.AllowDownload : SmartShareMode.PreviewOnly);
        TimeSpan? duration = SmartShareDurationMinutes > 0 ? TimeSpan.FromMinutes(SmartShareDurationMinutes) : null;

        // Instant reuse if an active link already exists for this exact file & mode (zero duplicate rows!)
        var existing = _smartShare.GetActiveShares().FirstOrDefault(s => s.FileId == fileId && s.Mode == mode);
        if (existing is not null)
        {
            LastSmartShareUrl = existing.EffectiveUrl;
            try { Clipboard.SetText(existing.EffectiveUrl); } catch { }
            RefreshActiveSmartShares();
            if (openInBrowserAfter) OpenSmartShareInBrowser(existing);
            else
            {
                _toast(
                    _isArabic() ? "الرابط نشط بالفعل — تم النسخ" : "Link Already Active — Copied",
                    existing.EffectiveUrl,
                    "info");
                _setStatus(_isArabic() ? "تم نسخ الرابط النشط دون تكرار" : "Existing share link copied");
            }
            return;
        }

        // Per-file single-flight guard: prevents duplicate clicks on the same file WITHOUT locking other files!
        if (_pendingShareCts.ContainsKey(fileId))
            return;

        var cts = new CancellationTokenSource();
        _pendingShareCts[fileId] = cts;
        UpdatePendingShareState();
        try
        {
            _setStatus(_isArabic() ? $"جارٍ إنشاء رابط بث ذكي لـ {target.Name}…" : $"Creating smart stream link for {target.Name}…");
            var res = await _smartShare.CreateShareLinkAsync(
                target.FileId.Value,
                target.Name,
                target.SizeBytes,
                target.MimeType,
                mode,
                duration,
                async (destPath, token) =>
                {
                    var dl = await _files.DownloadAsync(fileId, destPath, null, token).ConfigureAwait(false);
                    return dl.IsSuccess
                        ? Result.Success()
                        : Result.Failure(dl.Error?.Kind ?? ErrorKind.Storage, dl.Error?.Message ?? "Download failed.");
                },
                cts.Token);

            if (!res.IsSuccess || res.Value is null)
            {
                if (res.Error?.Kind == ErrorKind.Cancelled)
                {
                    _setStatus(_isArabic() ? "تم إلغاء إنشاء رابط المشاركة" : "Share link creation cancelled");
                    return;
                }
                _setStatus(_isArabic() ? "تعذّر إنشاء رابط المشاركة" : "Smart share link failed");
                _showError("Smart Share Error", res.Error?.Message ?? "Could not create smart share link.");
                return;
            }

            LastSmartShareUrl = res.Value.EffectiveUrl;
            try { Clipboard.SetText(res.Value.EffectiveUrl); } catch { }
            RefreshActiveSmartShares();
            if (openInBrowserAfter) OpenSmartShareInBrowser(res.Value);
            _toast(
                _isArabic() ? "تم إنشاء رابط البث والمشاركة" : "Smart Stream Link Ready",
                _isArabic() ? $"تم نسخ الرابط ({(res.Value.IsPublicLink ? "عام HTTPS" : "محلي LAN")} · {(mode == SmartShareMode.AllowDownload ? "معاينة + تحميل" : "معاينة فقط")}): {res.Value.EffectiveUrl}" : $"Copied link: {res.Value.EffectiveUrl}",
                "success");
            _setStatus(_isArabic() ? "رابط المشاركة نشط ومنسوخ للحافظة" : "Share link active & copied");
        }
        finally
        {
            if (_pendingShareCts.Remove(fileId, out var owned))
                owned.Dispose();
            UpdatePendingShareState();
        }
    }

    private void UpdatePendingShareState()
    {
        IsShareBusy = _pendingShareCts.Count > 0;
        foreach (var entry in PagedShareableVaultFiles)
            entry.IsSharePending = entry.FileId.HasValue && _pendingShareCts.ContainsKey(entry.FileId.Value);
        foreach (var entry in ShareableVaultFiles)
            entry.IsSharePending = entry.FileId.HasValue && _pendingShareCts.ContainsKey(entry.FileId.Value);
        if (SelectedSharedItem is not null)
            SelectedSharedItem.IsSharePending = SelectedSharedItem.FileId.HasValue && _pendingShareCts.ContainsKey(SelectedSharedItem.FileId.Value);
    }

    private void CancelAllPendingShares()
    {
        foreach (var kv in _pendingShareCts.ToArray())
        {
            try { kv.Value.Cancel(); } catch { }
        }
    }

    [RelayCommand]
    public void CopySmartShareUrl(SmartShareLinkInfo? link)
    {
        if (link is null || string.IsNullOrWhiteSpace(link.EffectiveUrl)) return;
        Clipboard.SetText(link.EffectiveUrl);
        _toast(_isArabic() ? "تم النسخ" : "Copied", link.EffectiveUrl, "info");
    }

    [RelayCommand]
    public void OpenSmartShareInBrowser(SmartShareLinkInfo? link)
    {
        if (link is null || string.IsNullOrWhiteSpace(link.EffectiveUrl)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.EffectiveUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _showError("Preview Error", ex.Message);
        }
    }

    [RelayCommand]
    public void RevokeSmartShare(SmartShareLinkInfo? link)
    {
        if (link is null) return;
        _smartShare.RevokeShare(link.Id);
        RefreshActiveSmartShares();
        _setStatus(_isArabic() ? $"تم إيقاف رابط {link.FileName}" : $"Share link revoked: {link.FileName}");
        _toast(_isArabic() ? "تم إيقاف الرابط" : "Link Revoked", link.FileName, "info");
    }

    [RelayCommand]
    public void RevokeAllSmartShares()
    {
        CancelAllPendingShares();
        if (ActiveSmartShares.Count == 0 && _pendingShareCts.Count == 0) return;
        _smartShare.RevokeAll();
        RefreshActiveSmartShares();
        _setStatus(_isArabic() ? "تم إيقاف جميع روابط المشاركة النشطة" : "All active share links stopped");
        _toast(_isArabic() ? "تم إيقاف جميع الروابط" : "All Links Revoked", _isArabic() ? "أُغلقت جميع روابط المشاركة النشطة." : "All active share links were stopped.", "info");
    }

    public void Clear()
    {
        CancelAllPendingShares();
        AllFiles.Clear();
        VisibleItems.Clear();
        RecentFiles.Clear();
        TrashItems.Clear();
        SelectedFileShares.Clear();
        ShareableVaultFiles.Clear();
        PagedShareableVaultFiles.Clear();
        ActiveSmartShares.Clear();
        FilteredActiveSmartShares.Clear();
        AvailableFolders.Clear();
        AvailableFolders.Add("/");
        _backStack.Clear();
        _forwardStack.Clear();
        CurrentFolderPath = "/";
        SelectedItem = null;
        SelectedSharedItem = null;
        NotifyHistoryFlags();
        OnPropertyChanged(nameof(HasActiveSmartShares));
        OnPropertyChanged(nameof(HasFilteredActiveSmartShares));
        OnPropertyChanged(nameof(ShowNoActiveSharesBanner));
        OnPropertyChanged(nameof(HasShareableVaultFiles));
    }

    public static ExplorerItem MapFileItem(CloudFileItem f) => new()
    {
        IsFolder = false,
        Name = f.Name,
        FolderPath = f.FolderPath,
        FullPath = f.FolderPath == "/" ? $"/{f.Name}" : $"{f.FolderPath}/{f.Name}",
        SizeBytes = f.SizeBytes,
        MimeType = f.MimeType,
        UpdatedAt = f.UpdatedAt,
        CreatedAt = f.CreatedAt,
        DeletedAt = f.DeletedAt,
        IsFavorite = f.IsFavorite,
        ProviderKey = f.ProviderKey,
        IsEncrypted = f.IsEncrypted,
        ContentHash = f.ContentHash,
        Status = f.Status,
        Version = f.Version,
        File = f
    };

    private static string GetParentPath(string path)
    {
        var idx = path.LastIndexOf('/');
        return idx <= 0 ? "/" : path[..idx];
    }
}
