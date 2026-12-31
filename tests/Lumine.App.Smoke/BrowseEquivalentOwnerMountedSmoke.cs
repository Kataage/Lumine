using Avalonia.Threading;
using Lumine.App;
using Lumine.Core;

internal static class BrowseEquivalentOwnerMountedSmoke
{
    internal static async Task RunAsync(string parent)
    {
        var root = Path.Combine(parent, "browse-equivalent-mounted-assets");
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(Path.Combine(root, "one.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        await using var window = new MainWindow(
            AppDataPaths.FromRoot(Path.Combine(parent, "browse-equivalent-mounted-data")),
            Lumine.App.Program.ResourcePolicy);
        window.Show();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? first = null, equivalent = null;
        try
        {
            await window.OpenLibraryAsync(root);
            var controls = window.BrowseControlsForSmoke
                ?? throw new InvalidOperationException("Mounted Browse controls unavailable.");
            await controls.ToggleTagScopeAsync("missing-owner-witness");
            if (window.CurrentRuntime?.AssetCount != 0 || window.CurrentShell is null)
                throw new InvalidOperationException("Expected mounted no-match grid for old query.");

            window.BrowseBeforeReadForSmokeAsync = async token =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            };
            first = controls.ClearTagScopesAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // Controls already report equivalent cleared state even though
            // the actual runtime is still displaying the empty old query.
            equivalent = controls.ClearTagScopesAsync();
            var oldCount = window.CurrentRuntime?.AssetCount;
            var oldSelection = window.CurrentShell.GridViewer.SelectedAssetIndex;
            Console.WriteLine(FormattableString.Invariant(
                $"[browse-equivalent-mounted-held] oldCount={oldCount}; oldSelection={oldSelection}; equivalentCompleted={equivalent.IsCompleted}"));
            if (oldCount != 0 || oldSelection != -1 || equivalent.IsCompleted)
                throw new InvalidOperationException("Equivalent filter returned while mounted grid still belonged to empty old query.");

            release.TrySetResult();
            await Task.WhenAll(first, equivalent);
            Dispatcher.UIThread.RunJobs();
            var shell = window.CurrentShell ?? throw new InvalidOperationException("Rebound shell unavailable.");
            if (window.CurrentRuntime?.AssetCount != 1)
                throw new InvalidOperationException("Equivalent filter did not await actual query publication.");
            shell.GridViewer.SelectAsset(0);
            await shell.ShowContextDetailAsync();
            if (!shell.ContextDetail.HasPreview || shell.ContextDetail.AssetId <= 0)
                throw new InvalidOperationException("Inspector did not display selected image after equivalent query owner completed.");
            Console.WriteLine("[browse-equivalent-mounted] cleared filter await implies live rebound grid and Inspector preview");
        }
        finally
        {
            release.TrySetResult();
            window.BrowseBeforeReadForSmokeAsync = null;
            if (first is not null) await first;
            if (equivalent is not null) await equivalent;
        }
    }
}
