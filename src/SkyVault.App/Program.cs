using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SkyVault.Core.Services;

namespace SkyVault.App;

public static class Program
{
    public static SingleInstanceGuard? InstanceGuard { get; private set; }
    public static bool LaunchedFromPostUpdate { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        LaunchedFromPostUpdate = args.Any(a =>
            string.Equals(a, "--post-update", StringComparison.OrdinalIgnoreCase));

        // Give a brief grace window if relaunched immediately after an update while the old process finishes tearing down
        TimeSpan waitTimeout = LaunchedFromPostUpdate
            ? TimeSpan.FromSeconds(5)
            : TimeSpan.FromMilliseconds(150);

        var guard = SingleInstanceGuard.AcquireOrSignalExisting(waitTimeout: waitTimeout);
        if (!guard.IsPrimaryInstance)
        {
            guard.Dispose();
            return;
        }

        InstanceGuard = guard;
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(p =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                _ = new App();
            });
        }
        finally
        {
            ReleaseInstanceGuard();
        }
    }

    public static void ReleaseInstanceGuard()
    {
        var guard = InstanceGuard;
        InstanceGuard = null;
        guard?.Dispose();
    }
}
