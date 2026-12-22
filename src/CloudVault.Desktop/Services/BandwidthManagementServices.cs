namespace CloudVault.Desktop.Services;

using System.Diagnostics;
using CloudVault.Desktop.Models;
using CloudVault.Domain.Entities;

public interface ITransferSettingsService
{
    TransferBandwidthPreferences Settings { get; }
    long EffectiveUploadLimitBps { get; }
    long EffectiveDownloadLimitBps { get; }
    int EffectiveMaxUploads { get; }
    int EffectiveMaxDownloads { get; }
    int EffectiveMaxTotal { get; }
    event Action? SettingsChanged;
    void ApplyPreset(TransferDirection direction, SpeedLimitPreset preset);
    void SetCustomKbps(TransferDirection direction, long kbps);
    void SetAdaptiveMode(AdaptiveTransferMode mode);
    void SetConcurrency(int maxUploads, int maxDownloads, int maxChunksPerFile, int maxTotal);
    void NotifyChanged();
}

public interface IBandwidthManager
{
    Task ConsumeAsync(TransferDirection direction, int byteCount, TransferPriority priority, CancellationToken ct);
    void UpdateLimits(long uploadLimitBps, long downloadLimitBps);
    void ReportUpstreamRateLimit(TimeSpan retryAfter);
    bool IsUpstreamRateLimited { get; }
    TimeSpan RemainingUpstreamBackoff { get; }
}

public interface ITransferPriorityService
{
    double ComputeFairScore(TransferEntry entry, DateTimeOffset now);
    IReadOnlyList<TransferEntry> OrderQueue(IEnumerable<TransferEntry> queued);
}

public interface ITransferScheduler
{
    Task AcquireSlotAsync(TransferEntry entry, CancellationToken ct);
    void ReleaseSlot(TransferEntry entry);
    void Enqueue(TransferEntry entry);
    int ActiveUploads { get; }
    int ActiveDownloads { get; }
}

public interface ITransferMetricsService
{
    void RecordBytes(TransferDirection direction, long byteCount);
    void RecordActiveCounts(int uploads, int downloads, long remainingBytes);
    void RecordUpstreamLimit(bool limited, string? message);
    TransferMetricsSnapshot GetSnapshot();
    void ResetSession();
}

public sealed class TransferSettingsService : ITransferSettingsService
{
    private readonly PreferencesService _prefs;

    public TransferBandwidthPreferences Settings => _prefs.Current.Bandwidth;
    public event Action? SettingsChanged;

    public TransferSettingsService(PreferencesService prefs)
    {
        _prefs = prefs;
    }

    public long RawUploadLimitBps => Settings.UploadPreset == SpeedLimitPreset.Custom
        ? Math.Max(16 * 1024, Settings.CustomUploadKbps * 1024)
        : Math.Max(0, (long)Settings.UploadPreset);

    public long RawDownloadLimitBps => Settings.DownloadPreset == SpeedLimitPreset.Custom
        ? Math.Max(16 * 1024, Settings.CustomDownloadKbps * 1024)
        : Math.Max(0, (long)Settings.DownloadPreset);

    public long EffectiveUploadLimitBps => ApplyAdaptiveScale(RawUploadLimitBps);
    public long EffectiveDownloadLimitBps => ApplyAdaptiveScale(RawDownloadLimitBps);

    public int EffectiveMaxUploads => Settings.AdaptiveMode switch
    {
        AdaptiveTransferMode.Performance => Math.Clamp(Settings.MaxSimultaneousUploads, 1, 8),
        AdaptiveTransferMode.Background => 1,
        _ => Math.Clamp(Math.Min(Settings.MaxSimultaneousUploads, 3), 1, 6)
    };

    public int EffectiveMaxDownloads => Settings.AdaptiveMode switch
    {
        AdaptiveTransferMode.Performance => Math.Clamp(Settings.MaxSimultaneousDownloads, 1, 8),
        AdaptiveTransferMode.Background => 1,
        _ => Math.Clamp(Math.Min(Settings.MaxSimultaneousDownloads, 3), 1, 6)
    };

    public int EffectiveMaxTotal => Settings.AdaptiveMode switch
    {
        AdaptiveTransferMode.Performance => Math.Clamp(Settings.MaxTotalConcurrentTransfers, 1, 12),
        AdaptiveTransferMode.Background => 1,
        _ => Math.Clamp(Math.Min(Settings.MaxTotalConcurrentTransfers, 4), 1, 8)
    };

    private long ApplyAdaptiveScale(long rawBps) => Settings.AdaptiveMode switch
    {
        AdaptiveTransferMode.Performance => rawBps,
        AdaptiveTransferMode.Background => rawBps == 0 ? 512 * 1024 : Math.Max(64 * 1024, (long)(rawBps * 0.35)),
        _ => rawBps == 0 ? 0 : Math.Max(64 * 1024, (long)(rawBps * 0.85))
    };

    public void ApplyPreset(TransferDirection direction, SpeedLimitPreset preset)
    {
        if (direction == TransferDirection.Upload) Settings.UploadPreset = preset;
        else Settings.DownloadPreset = preset;
        SaveAndNotify();
    }

    public void SetCustomKbps(TransferDirection direction, long kbps)
    {
        var clamped = Math.Clamp(kbps, 16, 1024 * 1024);
        if (direction == TransferDirection.Upload)
        {
            Settings.CustomUploadKbps = clamped;
            Settings.UploadPreset = SpeedLimitPreset.Custom;
        }
        else
        {
            Settings.CustomDownloadKbps = clamped;
            Settings.DownloadPreset = SpeedLimitPreset.Custom;
        }
        SaveAndNotify();
    }

    public void SetAdaptiveMode(AdaptiveTransferMode mode)
    {
        Settings.AdaptiveMode = mode;
        SaveAndNotify();
    }

    public void SetConcurrency(int maxUploads, int maxDownloads, int maxChunksPerFile, int maxTotal)
    {
        Settings.MaxSimultaneousUploads = Math.Clamp(maxUploads, 1, 8);
        Settings.MaxSimultaneousDownloads = Math.Clamp(maxDownloads, 1, 8);
        Settings.MaxConcurrentChunksPerFile = Math.Clamp(maxChunksPerFile, 1, 4);
        Settings.MaxTotalConcurrentTransfers = Math.Clamp(maxTotal, 1, 12);
        SaveAndNotify();
    }

    public void NotifyChanged() => SaveAndNotify();

    private void SaveAndNotify()
    {
        _prefs.Save();
        SettingsChanged?.Invoke();
    }
}

/// <summary>
/// Aggregate Token-Bucket bandwidth rate limiter shared across ALL concurrent transfers.
/// Supports dynamic limit updates without restarting or canceling active transfers.
/// Also tracks upstream HTTP 429 Retry-After cooldown windows separately from local limits.
/// </summary>
public sealed class BandwidthManager : IBandwidthManager
{
    private sealed class TokenBucket
    {
        private readonly object _lock = new();
        private double _tokens;
        private long _lastTicks = Stopwatch.GetTimestamp();
        private long _rateBps;

        public void SetRate(long bytesPerSecond)
        {
            lock (_lock)
            {
                Interlocked.Exchange(ref _rateBps, Math.Max(0, bytesPerSecond));
                var current = Interlocked.Read(ref _rateBps);
                if (current > 0)
                {
                    _tokens = Math.Min(_tokens, current);
                }
            }
        }

        public async Task ConsumeAsync(int bytes, TransferPriority priority, CancellationToken ct)
        {
            if (bytes <= 0) return;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var rate = Interlocked.Read(ref _rateBps);
                if (rate <= 0) return; // Unlimited

                int delayMs = 0;
                lock (_lock)
                {
                    var nowTicks = Stopwatch.GetTimestamp();
                    var elapsedSec = (double)(nowTicks - _lastTicks) / Stopwatch.Frequency;
                    _lastTicks = nowTicks;

                    // Refill tokens proportionally to elapsed time; cap burst at 1 second of rate.
                    _tokens = Math.Min(rate, _tokens + (elapsedSec * rate));

                    // Slight priority pacing weight so Critical/High claim tokens ahead of Background.
                    var weight = priority switch
                    {
                        TransferPriority.Critical => 0.85,
                        TransferPriority.High => 0.95,
                        TransferPriority.Normal => 1.0,
                        TransferPriority.Low => 1.15,
                        TransferPriority.Background => 1.35,
                        _ => 1.0
                    };
                    var cost = bytes * weight;

                    if (_tokens >= cost)
                    {
                        _tokens -= cost;
                        return;
                    }

                    var deficit = cost - _tokens;
                    delayMs = (int)Math.Clamp((deficit / rate) * 1000.0, 10, 400);
                }

                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }
    }

    private readonly TokenBucket _uploadBucket = new();
    private readonly TokenBucket _downloadBucket = new();
    private DateTimeOffset _upstreamBlockedUntil = DateTimeOffset.MinValue;

    public bool IsUpstreamRateLimited => DateTimeOffset.UtcNow < _upstreamBlockedUntil;
    public TimeSpan RemainingUpstreamBackoff => IsUpstreamRateLimited
        ? _upstreamBlockedUntil - DateTimeOffset.UtcNow
        : TimeSpan.Zero;

    public BandwidthManager(ITransferSettingsService settings)
    {
        UpdateLimits(settings.EffectiveUploadLimitBps, settings.EffectiveDownloadLimitBps);
        settings.SettingsChanged += () =>
            UpdateLimits(settings.EffectiveUploadLimitBps, settings.EffectiveDownloadLimitBps);
    }

    public void UpdateLimits(long uploadLimitBps, long downloadLimitBps)
    {
        _uploadBucket.SetRate(uploadLimitBps);
        _downloadBucket.SetRate(downloadLimitBps);
    }

    public void ReportUpstreamRateLimit(TimeSpan retryAfter)
    {
        var until = DateTimeOffset.UtcNow.Add(retryAfter);
        if (until > _upstreamBlockedUntil)
        {
            _upstreamBlockedUntil = until;
        }
    }

    public async Task ConsumeAsync(TransferDirection direction, int byteCount, TransferPriority priority, CancellationToken ct)
    {
        // Respect upstream HTTP 429 retry_after cooldown cleanly.
        while (IsUpstreamRateLimited)
        {
            var wait = RemainingUpstreamBackoff;
            if (wait <= TimeSpan.Zero) break;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(wait.TotalMilliseconds, 500)), ct).ConfigureAwait(false);
        }

        var bucket = direction == TransferDirection.Upload ? _uploadBucket : _downloadBucket;
        await bucket.ConsumeAsync(byteCount, priority, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Fair priority scheduler with age-based anti-starvation boost so Low/Background
/// transfers gradually rise and are never permanently starved.
/// </summary>
public sealed class TransferPriorityService : ITransferPriorityService
{
    public double ComputeFairScore(TransferEntry entry, DateTimeOffset now)
    {
        var baseScore = (int)entry.Priority * 100.0;
        var waitSeconds = Math.Max(0, (now - entry.StartedAt).TotalSeconds);
        // Aging boost: +1.5 points per second waited (capped at +600 to preserve Critical semantics).
        var agingBoost = Math.Min(600.0, waitSeconds * 1.5);
        return baseScore + agingBoost;
    }

    public IReadOnlyList<TransferEntry> OrderQueue(IEnumerable<TransferEntry> queued)
    {
        var now = DateTimeOffset.UtcNow;
        return queued.OrderByDescending(e => ComputeFairScore(e, now)).ToList();
    }
}

/// <summary>
/// Centralized transfer concurrency coordinator enforcing independent upload, download,
/// and total limits while honoring fair priority ordering.
/// </summary>
public sealed class TransferScheduler : ITransferScheduler
{
    private readonly ITransferSettingsService _settings;
    private readonly ITransferPriorityService _priority;
    private readonly object _gate = new();
    private readonly List<TransferEntry> _waiting = [];
    private int _activeUploads;
    private int _activeDownloads;

    public int ActiveUploads { get { lock (_gate) return _activeUploads; } }
    public int ActiveDownloads { get { lock (_gate) return _activeDownloads; } }

    public TransferScheduler(ITransferSettingsService settings, ITransferPriorityService priority)
    {
        _settings = settings;
        _priority = priority;
    }

    public void Enqueue(TransferEntry entry)
    {
        lock (_gate)
        {
            if (!_waiting.Contains(entry)) _waiting.Add(entry);
        }
    }

    public async Task AcquireSlotAsync(TransferEntry entry, CancellationToken ct)
    {
        Enqueue(entry);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                var ordered = _priority.OrderQueue(_waiting);
                var isTopCandidate = ordered.Count > 0 && ordered[0].Id == entry.Id;
                var total = _activeUploads + _activeDownloads;
                var dirAllowed = entry.Direction == TransferDirection.Upload
                    ? _activeUploads < _settings.EffectiveMaxUploads
                    : _activeDownloads < _settings.EffectiveMaxDownloads;

                if (total < _settings.EffectiveMaxTotal && dirAllowed && (isTopCandidate || total == 0))
                {
                    _waiting.Remove(entry);
                    if (entry.Direction == TransferDirection.Upload) _activeUploads++;
                    else _activeDownloads++;
                    return;
                }
            }

            await Task.Delay(120, ct).ConfigureAwait(false);
        }
    }

    public void ReleaseSlot(TransferEntry entry)
    {
        lock (_gate)
        {
            _waiting.Remove(entry);
            if (entry.Direction == TransferDirection.Upload)
                _activeUploads = Math.Max(0, _activeUploads - 1);
            else
                _activeDownloads = Math.Max(0, _activeDownloads - 1);
        }
    }
}

public sealed class TransferMetricsService : ITransferMetricsService
{
    private readonly object _lock = new();
    private readonly Queue<(DateTimeOffset At, TransferDirection Dir, long Bytes)> _window = new();
    private long _totalBytes;
    private long _sessionStartTicks = Stopwatch.GetTimestamp();
    private double _peakBps;
    private int _activeUploads;
    private int _activeDownloads;
    private long _remainingBytes;
    private bool _upstreamLimited;
    private string? _upstreamMsg;

    public void RecordBytes(TransferDirection direction, long byteCount)
    {
        if (byteCount <= 0) return;
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            _window.Enqueue((now, direction, byteCount));
            _totalBytes += byteCount;
            Trim(now);
            var totalNow = CurrentUpLocked(now) + CurrentDownLocked(now);
            if (totalNow > _peakBps) _peakBps = totalNow;
        }
    }

    public void RecordActiveCounts(int uploads, int downloads, long remainingBytes)
    {
        lock (_lock)
        {
            _activeUploads = uploads;
            _activeDownloads = downloads;
            _remainingBytes = Math.Max(0, remainingBytes);
        }
    }

    public void RecordUpstreamLimit(bool limited, string? message)
    {
        lock (_lock)
        {
            _upstreamLimited = limited;
            _upstreamMsg = message;
        }
    }

    public TransferMetricsSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            Trim(now);
            var up = CurrentUpLocked(now);
            var down = CurrentDownLocked(now);
            var elapsed = Math.Max(1.0, (double)(Stopwatch.GetTimestamp() - _sessionStartTicks) / Stopwatch.Frequency);
            var avg = _totalBytes / elapsed;
            var combined = up + down;
            var eta = (_activeUploads + _activeDownloads) > 0 && combined > 1
                ? TransferService.FormatEta(_remainingBytes, combined)
                : "—";

            return new TransferMetricsSnapshot(
                CurrentUploadBps: up,
                CurrentDownloadBps: down,
                AverageSpeedBps: avg,
                PeakSpeedBps: _peakBps,
                ActiveUploads: _activeUploads,
                ActiveDownloads: _activeDownloads,
                TotalTransferredBytes: _totalBytes,
                EstimatedRemaining: eta,
                IsUpstreamRateLimited: _upstreamLimited,
                UpstreamLimitMessage: _upstreamMsg);
        }
    }

    public void ResetSession()
    {
        lock (_lock)
        {
            _window.Clear();
            _totalBytes = 0;
            _peakBps = 0;
            _sessionStartTicks = Stopwatch.GetTimestamp();
        }
    }

    private void Trim(DateTimeOffset now)
    {
        var cutoff = now.AddSeconds(-3);
        while (_window.Count > 0 && _window.Peek().At < cutoff) _window.Dequeue();
    }

    private double CurrentUpLocked(DateTimeOffset now)
        => _window.Where(x => x.Dir == TransferDirection.Upload).Sum(x => x.Bytes) / 3.0;

    private double CurrentDownLocked(DateTimeOffset now)
        => _window.Where(x => x.Dir == TransferDirection.Download).Sum(x => x.Bytes) / 3.0;
}
