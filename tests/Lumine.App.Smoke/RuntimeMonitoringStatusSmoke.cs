using Avalonia.Threading;
using Lumine.App;
using Lumine.Core;

internal static class RuntimeMonitoringStatusSmoke
{
    internal static async Task RunAsync(string tempRoot)
    {
        var first = Path.Combine(tempRoot, "monitor-status-first");
        var second = Path.Combine(tempRoot, "monitor-status-second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        var image = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(Path.Combine(first, "one.png"), image);
        await File.WriteAllBytesAsync(Path.Combine(second, "two.png"), image);
        var current = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completions = new Queue<Task>([current.Task, retired.Task, closing.Task]);

        // Actual MainWindow, runtime open/reconcile/switch/close and status
        // HUD. Only monitor completion is injected; OS watcher failure is
        // separately represented by its tested processor health transition.
        await using var window = new MainWindow(
            AppDataPaths.FromRoot(Path.Combine(tempRoot, "monitor-status-data")),
            Lumine.App.Program.ResourcePolicy);
        window.RuntimeMonitorCompletionForSmoke = _ => completions.Dequeue();
        window.Show();
        try
        {
            await window.OpenLibraryAsync(first);
            Require(window.CurrentRuntime is not null && string.IsNullOrEmpty(window.MonitoringWarningForSmoke),
                "Normal runtime launch showed a terminal monitoring warning.");

            await window.RescanActiveLibraryForSmokeAsync();
            Require(string.IsNullOrEmpty(window.MonitoringWarningForSmoke),
                "Ordinary reconciliation was mistaken for terminal monitoring loss.");

            current.TrySetException(new IOException("Synthetic terminal monitor failure."));
            await UntilAsync(() => !string.IsNullOrEmpty(window.MonitoringWarningForSmoke));
            var warning = window.MonitoringWarningForSmoke;
            Require(window.StatusSurfaceVisibleForSmoke
                && warning.Contains("開き直", StringComparison.Ordinal),
                "Current monitor failure did not show the recovery warning.");

            await window.RescanActiveLibraryForSmokeAsync();
            Require(window.MonitoringWarningForSmoke == warning && window.StatusSurfaceVisibleForSmoke,
                "Manual reconciliation or transient status cleared terminal monitor warning.");

            window.NavigateForSmoke("設定");
            Dispatcher.UIThread.RunJobs();
            Require(!window.StatusSurfaceVisibleForSmoke && window.MonitoringWarningForSmoke == warning,
                "Settings navigation destroyed the persistent monitoring status.");
            window.NavigateForSmoke("ライブラリ");
            Dispatcher.UIThread.RunJobs();
            Require(window.StatusSurfaceVisibleForSmoke && window.MonitoringWarningForSmoke == warning,
                "Returning to Browse lost current monitor warning.");

            await window.OpenLibraryAsync(second);
            Require(string.IsNullOrEmpty(window.MonitoringWarningForSmoke),
                "Switching runtime retained the previous monitoring failure.");
            await window.OpenLibraryAsync(first);
            retired.TrySetException(new IOException("Retired monitor failure."));
            _ = retired.Task.Exception;
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(25);
            Require(string.IsNullOrEmpty(window.MonitoringWarningForSmoke),
                "Retired monitor fault appeared on the current runtime.");

            closing.TrySetException(new IOException("Concurrent shutdown monitor failure."));
            await window.DisposeAsync();
            Require(string.IsNullOrEmpty(window.MonitoringWarningForSmoke),
                "Close retained a terminal monitoring warning.");
            _ = closing.Task.Exception;
        }
        finally
        {
            window.RuntimeMonitorCompletionForSmoke = null;
            current.TrySetResult();
            retired.TrySetResult();
            closing.TrySetResult();
        }
        Console.WriteLine("[runtime-monitor-status] current terminal fault visible, transient reconcile ignored, switch/close isolate retired fault");
    }

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!predicate())
        {
            deadline.Token.ThrowIfCancellationRequested();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, deadline.Token);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
