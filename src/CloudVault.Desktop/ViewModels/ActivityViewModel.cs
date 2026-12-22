namespace CloudVault.Desktop.ViewModels;

using System.Collections.ObjectModel;
using CloudVault.Application.Services;
using CloudVault.Desktop.Models;
using CommunityToolkit.Mvvm.ComponentModel;

/// <summary>
/// Manages user-facing toast notifications and the SQLite audit/activity log view.
/// </summary>
public sealed class ActivityViewModel : ObservableObject
{
    private readonly FileManagerService _files;
    private readonly Func<bool> _notificationsEnabled;
    private readonly bool _enableAutoDismiss;

    public ActivityViewModel(
        FileManagerService files,
        Func<bool>? notificationsEnabled = null,
        bool enableAutoDismiss = true)
    {
        _files = files;
        _notificationsEnabled = notificationsEnabled ?? (() => true);
        _enableAutoDismiss = enableAutoDismiss;
    }

    public ObservableCollection<ActivityItem> ActivityLog { get; } = [];
    public ObservableCollection<ToastNotification> Toasts { get; } = [];

    public void PushToast(string title, string message, string kind = "info")
    {
        if (!_notificationsEnabled()) return;
        var toast = new ToastNotification { Title = title, Message = message, Kind = kind };
        Toasts.Insert(0, toast);
        while (Toasts.Count > 4) Toasts.RemoveAt(Toasts.Count - 1);

        if (!_enableAutoDismiss) return;

        _ = Task.Run(async () =>
        {
            await Task.Delay(4000);
            System.Windows.Application.Current?.Dispatcher.Invoke(() => Toasts.Remove(toast));
        });
    }

    public async Task RefreshAuditEventsAsync(int limit = 50, CancellationToken ct = default)
    {
        var audit = await _files.GetAuditEventsAsync(limit, ct);
        ActivityLog.Clear();
        if (audit.IsSuccess && audit.Value is not null)
        {
            foreach (var a in audit.Value)
                ActivityLog.Add(new ActivityItem("IconActivity", a.Action.Replace('_', ' '), a.Summary, a.CreatedAt));
        }
    }

    public void Clear()
    {
        ActivityLog.Clear();
        Toasts.Clear();
    }
}
