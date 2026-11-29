namespace SkyVault.App.Services;

public sealed class DeviceWatcherService : IDisposable
{
    private readonly PeriodicTimer _timer = new(TimeSpan.FromSeconds(2.5));
    private readonly CancellationTokenSource _cts = new();
    private string _previousSignature = string.Empty;
    private Task? _loopTask;

    public event EventHandler<bool>? RemovableDrivesChanged;

    public void Start()
    {
        _previousSignature = CaptureSignature();
        _loopTask = Task.Run(MonitorLoopAsync);
    }

    private async Task MonitorLoopAsync()
    {
        try
        {
            while (await _timer.WaitForNextTickAsync(_cts.Token))
            {
                string current = CaptureSignature();
                if (!string.Equals(current, _previousSignature, StringComparison.Ordinal))
                {
                    bool added = current.Length > _previousSignature.Length;
                    _previousSignature = current;
                    RemovableDrivesChanged?.Invoke(this, added);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
    }

    private static string CaptureSignature()
    {
        try
        {
            var parts = DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType == DriveType.Removable)
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .Select(d => $"{d.Name}:{d.TotalSize}");
            return string.Join("|", parts);
        }
        catch
        {
            return string.Empty;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _timer.Dispose();
        _cts.Dispose();
    }
}
