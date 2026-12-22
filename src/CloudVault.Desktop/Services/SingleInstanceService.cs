namespace CloudVault.Desktop.Services;

using System.Runtime.InteropServices;

/// <summary>
/// Hardened single-instance coordinator using a per-user named Mutex and EventWaitHandle
/// with ThreadPool.RegisterWaitForSingleObject (zero permanent polling threads).
/// Handles simultaneous launch races, foreground activation rights, and clean unregister.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    private const string MutexName = @"Local\CloudVault.Desktop.SingleInstance.v1";
    private const string ActivateEventName = @"Local\CloudVault.Desktop.Activate.v1";
    private const int AsfwAny = -1;

    private Mutex? _mutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _waitHandle;
    private bool _ownsMutex;
    private bool _disposed;

    public bool TryAcquireOrSignalExisting()
    {
        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
            _ownsMutex = createdNew;

            if (!createdNew)
            {
                SignalExistingInstanceWithRetry();
                return false;
            }

            // Ensure activation event exists immediately after acquiring mutex ownership
            _activateEvent = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, ActivateEventName);
            return true;
        }
        catch (AbandonedMutexException)
        {
            // Previous instance terminated unexpectedly; OS granted us ownership safely.
            _ownsMutex = true;
            _activateEvent = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, ActivateEventName);
            return true;
        }
        catch
        {
            // Never block application startup if OS synchronization object creation fails.
            return true;
        }
    }

    public void StartListening(Action onActivateRequested)
    {
        if (_activateEvent is null || _waitHandle is not null || _disposed) return;

        _waitHandle = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, timedOut) =>
            {
                if (!timedOut && !_disposed)
                {
                    onActivateRequested();
                }
            },
            state: null,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: false);
    }

    private static void SignalExistingInstanceWithRetry()
    {
        // Grant primary instance permission to raise itself to the foreground.
        try { AllowSetForegroundWindow(AsfwAny); } catch { }

        // Bounded retry handles simultaneous launch races (including cold single-file self-extract)
        // where instance #1 owns the Mutex but hasn't finished creating ActivateEventName yet.
        for (var attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ActivateEventName);
                existingEvent.Set();
                return;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                Thread.Sleep(80);
            }
            catch
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_waitHandle is not null)
        {
            try
            {
                using var completed = new ManualResetEvent(false);
                if (_waitHandle.Unregister(completed))
                {
                    completed.WaitOne(250);
                }
            }
            catch { }
            _waitHandle = null;
        }

        try { _activateEvent?.Dispose(); } catch { }
        _activateEvent = null;

        if (_ownsMutex && _mutex is not null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        try { _mutex?.Dispose(); } catch { }
        _mutex = null;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
}
