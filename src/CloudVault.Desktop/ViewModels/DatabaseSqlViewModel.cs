namespace CloudVault.Desktop.ViewModels;

using System.Collections.ObjectModel;
using System.Diagnostics;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

/// <summary>
/// Read-only Database & SQL Viewer ViewModel backing the dedicated SQL/ diagnostics panel.
/// Intentionally exposes NO arbitrary SQL execution capability.
/// </summary>
public sealed partial class DatabaseSqlViewModel : ObservableObject
{
    private readonly ISqlDiagnosticsService _sql;
    private readonly ILocalDatabaseMaintenance _dbMaintenance;
    private readonly Func<bool> _isArabic;
    private readonly Action<string, string, string> _toast;
    private readonly Action<string, string> _showError;

    public DatabaseSqlViewModel(
        ISqlDiagnosticsService sql,
        ILocalDatabaseMaintenance dbMaintenance,
        Func<bool> isArabic,
        Action<string, string, string> toast,
        Action<string, string> showError)
    {
        _sql = sql;
        _dbMaintenance = dbMaintenance;
        _isArabic = isArabic;
        _toast = toast;
        _showError = showError;
    }

    public SqlLogCategory[] LogCategories { get; } =
    [
        SqlLogCategory.Errors,
        SqlLogCategory.Migrations,
        SqlLogCategory.Transactions,
        SqlLogCategory.Performance,
        SqlLogCategory.Queries
    ];

    public SqlDiagnosticLevel[] DiagnosticLevels { get; } =
    [
        SqlDiagnosticLevel.Basic,
        SqlDiagnosticLevel.Detailed,
        SqlDiagnosticLevel.Debug
    ];

    public ObservableCollection<string> LogLines { get; } = [];
    public ObservableCollection<SqlMigrationRecord> Migrations { get; } = [];
    public ObservableCollection<SqlBackupEntryInfo> Backups { get; } = [];

    [ObservableProperty] private bool _isSqlTabActive;
    [ObservableProperty] private SqlLogCategory _selectedCategory = SqlLogCategory.Errors;
    [ObservableProperty] private SqlDiagnosticLevel _diagnosticLevel = SqlDiagnosticLevel.Basic;
    [ObservableProperty] private string _metricsSummaryText = "—";
    [ObservableProperty] private string _integrityStatusText = "—";
    [ObservableProperty] private string _sqlPathLabel = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _isBusy;

    public bool IsActivityTabActive => !IsSqlTabActive;

    partial void OnIsSqlTabActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(IsActivityTabActive));
        if (value) _ = RefreshAsync();
    }

    partial void OnSelectedCategoryChanged(SqlLogCategory value) => ReloadLogLines();

    partial void OnDiagnosticLevelChanged(SqlDiagnosticLevel value)
    {
        var cur = _sql.Options;
        _sql.UpdateOptions(cur with { DiagnosticLevel = value });
        RefreshMetrics();
    }

    [RelayCommand] public void ShowActivityTab() => IsSqlTabActive = false;
    [RelayCommand] public void ShowSqlTab() => IsSqlTabActive = true;
    [RelayCommand] public void SelectLogCategory(SqlLogCategory category) => SelectedCategory = category;

    [RelayCommand]
    public async Task RefreshAsync()
    {
        SqlPathLabel = _sql.SqlRootPath;
        DiagnosticLevel = _sql.Options.DiagnosticLevel;
        ReloadLogLines();
        RefreshMetrics();

        Backups.Clear();
        foreach (var b in _sql.ListCategorizedBackups()) Backups.Add(b);

        var migs = await _sql.GetMigrationHistoryAsync();
        Migrations.Clear();
        foreach (var m in migs) Migrations.Add(m);
    }

    [RelayCommand]
    public void OpenSqlDirectory()
    {
        try
        {
            System.IO.Directory.CreateDirectory(_sql.SqlRootPath);
            Process.Start(new ProcessStartInfo(_sql.SqlRootPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _showError("Open Folder Error", ex.Message);
        }
    }

    [RelayCommand]
    public async Task RunIntegrityCheckAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _dbMaintenance.CheckDatabaseIntegrityAsync();
            IntegrityStatusText = res.IsSuccess ? "PRAGMA integrity_check: OK" : (res.Error?.Message ?? "Integrity check failed.");
            _toast(
                _isArabic() ? "فحص سلامة قاعدة البيانات" : "Integrity Check",
                IntegrityStatusText,
                res.IsSuccess ? "success" : "warning");
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task CreateManualBackupAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _dbMaintenance.CreateBackupAsync("manual");
            if (!res.IsSuccess || res.Value is null)
            {
                _showError("Backup Failed", res.Error?.Message ?? "Could not create backup.");
                return;
            }
            StatusText = $"Verified backup: {res.Value.FileName} ({res.Value.FormattedSize})";
            _toast(_isArabic() ? "تم إنشاء نسخة احتياطية موثّقة" : "Verified Backup Created", res.Value.FileName, "success");
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ExportDiagnosticReportAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _sql.ExportDiagnosticReportAsync();
            if (!res.IsSuccess || res.Value is null)
            {
                _showError("Export Failed", res.Error?.Message ?? "Could not export report.");
                return;
            }
            StatusText = $"Report exported: {System.IO.Path.GetFileName(res.Value)}";
            _toast(_isArabic() ? "تم تصدير تقرير التشخيص" : "Diagnostic Report Exported", System.IO.Path.GetFileName(res.Value), "success");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ExportScriptsAndSchemaAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var res = await _sql.ExportOrganizedScriptsAsync();
            if (!res.IsSuccess)
            {
                _showError("Export Failed", res.Error?.Message ?? "Could not export SQL scripts.");
                return;
            }
            StatusText = $"Exported {res.Value} reference SQL scripts into SQL/Scripts/";
            _toast(_isArabic() ? "تم تصدير السكربتات الآمنة" : "Safe Scripts Exported", StatusText, "success");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void RunRetentionCleanup()
    {
        var removed = _sql.ApplyRetentionCleanup();
        StatusText = $"Retention cleanup removed {removed} expired item(s).";
        _toast(_isArabic() ? "تنظيف السجلات والنسخ" : "Retention Cleanup", StatusText, "info");
        _ = RefreshAsync();
    }

    private void ReloadLogLines()
    {
        LogLines.Clear();
        foreach (var line in _sql.ReadLogLines(SelectedCategory, 200))
        {
            LogLines.Add(line);
        }
    }

    private void RefreshMetrics()
    {
        var snap = _sql.GetPerformanceSnapshot();
        MetricsSummaryText =
            $"DB: {ByteFormatter.Format(snap.DatabaseSizeBytes)}  ·  " +
            $"WAL: {ByteFormatter.Format(snap.WalSizeBytes)}  ·  " +
            $"Ops: {snap.TotalOperations}  ·  " +
            $"Errors: {snap.FailedOperations}  ·  " +
            $"Slow: {snap.SlowQueries} (≥{snap.SlowQueryThresholdMs}ms)  ·  " +
            $"Avg: {snap.AvgQueryDurationMs:0.##}ms  ·  " +
            $"Max: {snap.MaxQueryDurationMs}ms";
    }
}
