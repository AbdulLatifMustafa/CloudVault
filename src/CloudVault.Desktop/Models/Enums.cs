namespace CloudVault.Desktop.Models;

public enum NavigationSection
{
    Overview,
    MyFiles,
    Recent,
    Favorites,
    SharedWithMe,
    Trash,
    Uploads,
    Downloads,
    TransferHistory,
    Storage,
    Devices,
    Activity,
    Settings
}

public enum AppThemeMode
{
    Dark,
    Light,
    System
}

public enum ExplorerViewMode
{
    Grid,
    List,
    Columns
}

public enum LayoutProfile
{
    LargeDesktop,
    StandardDesktop,
    CompactDesktop,
    SmallWindow
}

public enum SidebarDisplayMode
{
    Expanded,
    Compact,
    Rail
}

public enum FileSortField
{
    Name,
    Date,
    Size,
    Type
}

public enum TransferDirection
{
    Upload,
    Download
}

public enum TransferStatus
{
    Queued,
    Running,
    Paused,
    Completed,
    Failed,
    Canceled
}

public sealed record BreadcrumbSegment(string Name, string Path, bool IsLast);
