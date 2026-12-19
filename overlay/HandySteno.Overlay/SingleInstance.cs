namespace HandySteno.Overlay;

/// <summary>
/// One running copy per user. A second launch asks the first to show its window and leaves:
/// two copies would start two cores over the same files. The demo has a lock of its own.
/// </summary>
/// <remarks>Exit is set by the installer (installer/processes.ps1): closing a window only hides it.</remarks>
internal enum LaunchAction { Show, Prepare, Records, Recent, Exit }

internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex mutex;
    private readonly Dictionary<LaunchAction, EventWaitHandle> wakes;
    private readonly List<RegisteredWaitHandle> waiting = [];

    private SingleInstance(Mutex mutex, string name)
    {
        this.mutex = mutex;
        wakes = Enum.GetValues<LaunchAction>().ToDictionary(action => action,
            action => new EventWaitHandle(false, EventResetMode.AutoReset, EventName(name, action)));
    }

    private static string EventName(string name, LaunchAction action) => name + "-" + action.ToString().ToLowerInvariant();

    /// <summary>Null when another copy runs; it has been asked to show itself.</summary>
    /// <param name="wait">After an update the new version starts while the old one is still closing.</param>
    public static SingleInstance? Take(string name, TimeSpan wait, LaunchAction action = LaunchAction.Show)
    {
        var mutex = new Mutex(false, name + "-one");
        bool owned;
        try { owned = mutex.WaitOne(wait); }
        catch (AbandonedMutexException) { owned = true; } // The copy before has crashed: the files are free.
        if (!owned)
        {
            try
            {
                using var other = EventWaitHandle.OpenExisting(EventName(name, action));
                other.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { } // It is still starting or already leaving.
            mutex.Dispose();
            return null;
        }
        return new SingleInstance(mutex, name);
    }

    /// <summary>Runs on a pool thread each time another copy was started.</summary>
    public void OnSecondCopy(Action<LaunchAction> show)
    {
        foreach (var (action, wake) in wakes)
            waiting.Add(ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => show(action), null, Timeout.Infinite, false));
    }

    /// <summary>On the thread that took the lock.</summary>
    public void Dispose()
    {
        foreach (var wait in waiting) wait.Unregister(null);
        foreach (var wake in wakes.Values) wake.Dispose();
        mutex.ReleaseMutex();
        mutex.Dispose();
    }
}
