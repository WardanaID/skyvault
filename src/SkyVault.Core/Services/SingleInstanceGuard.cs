using System.Runtime.InteropServices;

namespace SkyVault.Core.Services;

/// <summary>
/// Enforces single-instance execution per Windows user session using a named OS Mutex,
/// and wakes/focuses the existing instance via a named EventWaitHandle when a second
/// instance is launched.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultInstanceKey = "SkyVault_SingleInstance_8E9B7421-54C6-4D89-9E12-7D3F8B421A90";
    private const uint AsfwAny = 0xFFFFFFFF;

    private readonly string _activateEventName;
    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activateEvent;
    private ManualResetEventSlim? _stopEvent;
    private Thread? _listenerThread;
    private int _disposed;

    public bool IsPrimaryInstance { get; }

    public event EventHandler? SecondInstanceActivated;

    private SingleInstanceGuard(
        string activateEventName,
        Mutex? mutex,
        bool ownsMutex)
    {
        _activateEventName = activateEventName;
        _mutex = mutex;
        _ownsMutex = ownsMutex;
        IsPrimaryInstance = ownsMutex;

        if (ownsMutex)
        {
            StartActivationListener();
        }
    }

    /// <summary>
    /// Attempts to acquire the single-instance lock. If another instance is already running,
    /// signals it to restore/focus its window and returns a guard with <see cref="IsPrimaryInstance"/> = false.
    /// </summary>
    public static SingleInstanceGuard AcquireOrSignalExisting(
        string? instanceKey = null,
        TimeSpan? waitTimeout = null,
        bool signalExistingOnConflict = true)
    {
        string safeKey = string.IsNullOrWhiteSpace(instanceKey) ? DefaultInstanceKey : instanceKey.Trim();
        string mutexName = $@"Local\{safeKey}_Mutex";
        string activateEventName = $@"Local\{safeKey}_Activate";
        TimeSpan timeout = waitTimeout ?? TimeSpan.Zero;

        var mutex = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
        bool acquired = createdNew;

        if (!acquired && timeout > TimeSpan.Zero)
        {
            try
            {
                acquired = mutex.WaitOne(timeout, exitContext: false);
            }
            catch (AbandonedMutexException)
            {
                // Previous process terminated abruptly; OS transferred ownership to this instance.
                acquired = true;
            }
        }

        if (acquired)
        {
            return new SingleInstanceGuard(activateEventName, mutex, ownsMutex: true);
        }

        mutex.Dispose();

        if (signalExistingOnConflict)
        {
            SignalExistingInstance(activateEventName);
        }

        return new SingleInstanceGuard(activateEventName, mutex: null, ownsMutex: false);
    }

    public static bool SignalExistingInstance(string? activateEventName = null)
    {
        string targetName = string.IsNullOrWhiteSpace(activateEventName)
            ? $@"Local\{DefaultInstanceKey}_Activate"
            : activateEventName;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                AllowSetForegroundWindow(AsfwAny);
            }
        }
        catch
        {
        }

        try
        {
            if (OperatingSystem.IsWindows() &&
                EventWaitHandle.TryOpenExisting(targetName, out var existingEvent))
            {
                using (existingEvent)
                {
                    return existingEvent.Set();
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private void StartActivationListener()
    {
        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, _activateEventName);
            _stopEvent = new ManualResetEventSlim(false);

            _listenerThread = new Thread(ListenLoop)
            {
                IsBackground = true,
                Name = "SkyVault.SingleInstanceListener"
            };
            _listenerThread.Start();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.LogWarning("SingleInstance", $"Gagal memulai listener aktivasi instans tunggal: {ex.Message}");
        }
    }

    private void ListenLoop()
    {
        if (_activateEvent is null || _stopEvent is null)
        {
            return;
        }

        var handles = new WaitHandle[] { _activateEvent, _stopEvent.WaitHandle };

        while (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                int signaledIndex = WaitHandle.WaitAny(handles);
                if (signaledIndex == 1 || Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }

                if (signaledIndex == 0)
                {
                    try
                    {
                        SecondInstanceActivated?.Invoke(this, EventArgs.Empty);
                    }
                    catch (Exception ex)
                    {
                        AppDiagnosticsLogger.LogWarning("SingleInstance", $"Gagal memfokuskan jendela utama saat instans kedua dijalankan: {ex.Message}");
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _stopEvent?.Set(); } catch { }

        try
        {
            if (_listenerThread is { IsAlive: true } && Thread.CurrentThread != _listenerThread)
            {
                _listenerThread.Join(TimeSpan.FromMilliseconds(300));
            }
        }
        catch
        {
        }

        try { _activateEvent?.Dispose(); } catch { }
        try { _stopEvent?.Dispose(); } catch { }
        _activateEvent = null;
        _stopEvent = null;
        _listenerThread = null;

        if (_mutex is not null)
        {
            if (_ownsMutex)
            {
                try { _mutex.ReleaseMutex(); } catch { }
                _ownsMutex = false;
            }

            try { _mutex.Dispose(); } catch { }
            _mutex = null;
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);
}
