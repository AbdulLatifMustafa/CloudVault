namespace CloudVault.Desktop.Services;

using System.Runtime.InteropServices;
using System.Windows.Interop;
using CloudVault.Infrastructure.Persistence;

/// <summary>
/// Ultra-lightweight, zero-dependency native Win32 notification-area (System Tray) icon
/// using Shell_NotifyIconW + hidden HwndSource + Unicode TrackPopupMenuEx.
/// - Zero extra NuGet packages, zero WinForms assembly load, zero polling/timers.
/// - Supports Arabic RTL menus (TPM_LAYOUTRTL), Explorer restart recovery (TaskbarCreated),
///   native desktop balloon notifications (NIF_INFO), and clean disposal.
/// </summary>
public sealed class NativeTrayIconService : IDisposable
{
    private const int WmUser = 0x0400;
    private const int WmTrayCallback = WmUser + 0x51A;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NimSetVersion = 0x00000004;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;

    private const uint NiifInfo = 0x00000001;
    private const uint NiifWarning = 0x00000002;
    private const uint NiifError = 0x00000003;

    private const uint NotifyIconVersion4 = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfGrayed = 0x00000001;
    private const uint MfDisabled = 0x00000002;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmBottomAlign = 0x0020;
    private const uint TpmLayoutRtl = 0x8000;

    private const int CmdOpen = 1001;
    private const int CmdSettings = 1002;
    private const int CmdExit = 1003;

    private const uint TrayIconId = 1;

    private readonly AppFileLogger? _appLogger;
    private HwndSource? _hwndSource;
    private IntPtr _iconHandle;
    private bool _ownsIconHandle;
    private uint _taskbarCreatedMsg;
    private bool _isAdded;
    private bool _isVisible;
    private bool _disposed;
    private string _tooltip = "CloudVault";
    private string _openLabel = "Open CloudVault";
    private string _activityLabel = "Transfers: Idle";
    private string _settingsLabel = "Open Settings";
    private string _exitLabel = "Exit CloudVault";
    private bool _isRtl;

    public bool IsAvailable { get; private set; }
    public bool IsVisible => _isVisible && _isAdded;

    public event Action? OpenRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    public NativeTrayIconService(AppFileLogger? appLogger = null)
    {
        _appLogger = appLogger;
    }

    public bool Initialize()
    {
        if (_disposed) return false;
        if (_hwndSource is not null) return IsAvailable;

        try
        {
            var parameters = new HwndSourceParameters("CloudVault.TrayHost")
            {
                Width = 0,
                Height = 0,
                WindowStyle = unchecked((int)0x80000000) // WS_POPUP (hidden message-only host)
            };
            _hwndSource = new HwndSource(parameters);
            _hwndSource.AddHook(WndProc);

            _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
            (_iconHandle, _ownsIconHandle) = LoadExecutableIcon();
            IsAvailable = _hwndSource.Handle != IntPtr.Zero && _iconHandle != IntPtr.Zero;
            return IsAvailable;
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            _appLogger?.Write("WARN", "Tray", "Native tray icon host initialization failed.", ex);
            return false;
        }
    }

    public bool SetVisible(bool visible)
    {
        if (_disposed) return false;
        _isVisible = visible;

        if (!visible)
        {
            return RemoveIconFromShell();
        }

        if (!Initialize()) return false;
        return AddOrModifyIcon(isAdd: !_isAdded);
    }

    public void UpdateMenuAndTooltip(
        string tooltip,
        string openLabel,
        string activityLabel,
        string settingsLabel,
        string exitLabel,
        bool isRtl)
    {
        _tooltip = Truncate(tooltip, 127);
        _openLabel = openLabel;
        _activityLabel = activityLabel;
        _settingsLabel = settingsLabel;
        _exitLabel = exitLabel;
        _isRtl = isRtl;

        if (_isAdded && _isVisible && !_disposed)
        {
            AddOrModifyIcon(isAdd: false);
        }
    }

    public bool ShowNotification(string title, string message, bool isError = false, bool isWarning = false)
    {
        if (_disposed || !_isAdded || _hwndSource is null) return false;

        try
        {
            var nid = CreateBaseNotifyIconData();
            nid.uFlags = NifInfo;
            nid.szInfoTitle = Truncate(title, 63);
            nid.szInfo = Truncate(message, 255);
            nid.dwInfoFlags = isError ? NiifError : (isWarning ? NiifWarning : NiifInfo);
            return Shell_NotifyIconW(NimModify, ref nid);
        }
        catch (Exception ex)
        {
            _appLogger?.Write("WARN", "Tray", "Desktop notification delivery failed.", ex);
            return false;
        }
    }

    /// <summary>
    /// Simulates Explorer restart recovery by re-registering the tray icon if it should be visible.
    /// </summary>
    public bool RecoverAfterExplorerRestart()
    {
        if (_disposed || !_isVisible || !IsAvailable) return false;
        _isAdded = false;
        return AddOrModifyIcon(isAdd: true);
    }

    private bool AddOrModifyIcon(bool isAdd)
    {
        if (_hwndSource is null || _iconHandle == IntPtr.Zero) return false;
        try
        {
            var nid = CreateBaseNotifyIconData();
            nid.uFlags = NifMessage | NifIcon | NifTip;
            nid.szTip = _tooltip;

            var ok = Shell_NotifyIconW(isAdd ? NimAdd : NimModify, ref nid);
            if (isAdd && ok)
            {
                _isAdded = true;
                nid.uTimeoutOrVersion = NotifyIconVersion4;
                Shell_NotifyIconW(NimSetVersion, ref nid);
            }
            return ok;
        }
        catch (Exception ex)
        {
            _appLogger?.Write("WARN", "Tray", "Shell_NotifyIconW operation failed.", ex);
            return false;
        }
    }

    private bool RemoveIconFromShell()
    {
        if (!_isAdded || _hwndSource is null) return true;
        try
        {
            var nid = CreateBaseNotifyIconData();
            Shell_NotifyIconW(NimDelete, ref nid);
            _isAdded = false;
            return true;
        }
        catch
        {
            _isAdded = false;
            return false;
        }
    }

    private NotifyIconData CreateBaseNotifyIconData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = _hwndSource?.Handle ?? IntPtr.Zero,
        uID = TrayIconId,
        uCallbackMessage = WmTrayCallback,
        hIcon = _iconHandle,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            RecoverAfterExplorerRestart();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WmTrayCallback)
        {
            var evt = lParam.ToInt32() & 0xFFFF;
            if (evt == WmLButtonDblClk)
            {
                OpenRequested?.Invoke();
                handled = true;
            }
            else if (evt is WmRButtonUp or WmContextMenu)
            {
                ShowNativeContextMenu(hwnd);
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowNativeContextMenu(IntPtr hwnd)
    {
        var hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            AppendMenuW(hMenu, MfString, (UIntPtr)CmdOpen, _openLabel);
            AppendMenuW(hMenu, MfString | MfDisabled | MfGrayed, UIntPtr.Zero, _activityLabel);
            AppendMenuW(hMenu, MfString, (UIntPtr)CmdSettings, _settingsLabel);
            AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MfString, (UIntPtr)CmdExit, _exitLabel);

            SetMenuDefaultItem(hMenu, CmdOpen, 0);
            SetForegroundWindow(hwnd);
            GetCursorPos(out var pt);

            var flags = TpmReturnCmd | TpmRightButton | TpmBottomAlign | (_isRtl ? TpmLayoutRtl : 0u);
            var selected = TrackPopupMenuEx(hMenu, flags, pt.X, pt.Y, hwnd, IntPtr.Zero);
            PostMessageW(hwnd, 0, IntPtr.Zero, IntPtr.Zero);

            switch (selected)
            {
                case CmdOpen: OpenRequested?.Invoke(); break;
                case CmdSettings: SettingsRequested?.Invoke(); break;
                case CmdExit: ExitRequested?.Invoke(); break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private static (IntPtr Handle, bool Owned) LoadExecutableIcon()
    {
        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var smallIcons = new IntPtr[1];
            var extracted = ExtractIconExW(exePath, 0, null, smallIcons, 1);
            if (extracted > 0 && smallIcons[0] != IntPtr.Zero)
                return (smallIcons[0], true);
        }
        // Shared system icon must NOT be passed to DestroyIcon
        return (LoadIconW(IntPtr.Zero, new IntPtr(32512)), false);
    }

    private static string Truncate(string? value, int maxLen)
        => string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= maxLen ? value : value[..maxLen]);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        RemoveIconFromShell();

        if (_iconHandle != IntPtr.Zero)
        {
            if (_ownsIconHandle) DestroyIcon(_iconHandle);
            _iconHandle = IntPtr.Zero;
            _ownsIconHandle = false;
        }

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }

        OpenRequested = null;
        SettingsRequested = null;
        ExitRequested = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointNative { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out PointNative lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);
}
