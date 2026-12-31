using Lumine.Library;

internal static class ObservationCoverageSmoke
{
    internal static async Task RunAsync(string tempRoot)
    {
        var root = Path.Combine(tempRoot, "observation-coverage");
        Directory.CreateDirectory(root);
        var db = new LibraryDatabase(Path.Combine(tempRoot, "observation-coverage.db"));
        await db.InitializeAsync();
        var repo = new LibraryRepository(db);
        var library = await repo.RegisterLibraryAsync("Coverage witness", root);
        var reconciler = new LibraryReconciler(repo);
        await using var processor = new LibraryChangeProcessor(library.Id, library, repo, reconciler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;

        // Ordinary monitored mutation must not advance the session-wide epoch.
        var catalog = processor.CatalogChangeVersion;
        var initial = processor.ContentObservationEpoch;
        await File.WriteAllBytesAsync(Path.Combine(root, "one.jpg"), new byte[] { 1, 2, 3 }, token);
        processor.Publish([new DirectoryChange(DirectoryChangeKind.Added, "one.jpg", null, DateTimeOffset.UtcNow)]);
        await processor.WaitForCatalogChangeAsync(catalog, token);
        Require(processor.CanReuseSessionObservation && processor.ContentObservationEpoch == initial,
            "Ordinary event altered observation coverage.");

        // Hold manual reconciliation inside its progress callback (mutation gate
        // still owned) and report an overflow. Retirement must not wait for it.
        using var held = new HeldProgress();
        var manual = Task.Run(() => processor.ReconcileNowAsync(held, token), token);
        try
        {
            await held.Entered.Task.WaitAsync(token);
            var begin = processor.ContentObservationEpoch;
            Require(begin > initial && !processor.CanReuseSessionObservation,
                "Reconciliation did not suspend ephemeral observation.");
            var signal = processor.WaitForContentObservationChangeAsync(begin, token);
            processor.Publish([new DirectoryChange(DirectoryChangeKind.Overflow, string.Empty, null, DateTimeOffset.UtcNow)]);
            var gap = await signal;
            Require(gap > begin && !processor.CanReuseSessionObservation && !manual.IsCompleted,
                "Overflow retirement waited for the reconciliation mutation gate.");
        }
        finally
        {
            held.Release.Set();
        }
        await manual;
        while (true)
        {
            var observed = processor.ContentObservationEpoch;
            if (processor.CanReuseSessionObservation) break;
            await processor.WaitForContentObservationChangeAsync(observed, token);
        }

        // Force the second overflow exactly between consuming the first
        // flag and draining its queue. The second sentinel is discarded by
        // that drain, so no unrelated mutation can wake its recovery.
        var reconciliations = processor.Diagnostics.Reconciliations;
        var injected = 0;
        processor.BeforeOverflowDrainForSmoke = () =>
        {
            if (Interlocked.Exchange(ref injected, 1) == 0)
                processor.Publish([new DirectoryChange(DirectoryChangeKind.Overflow, string.Empty, null, DateTimeOffset.UtcNow)]);
        };
        processor.Publish([new DirectoryChange(DirectoryChangeKind.Overflow, string.Empty, null, DateTimeOffset.UtcNow)]);
        while (true)
        {
            var observed = processor.ContentObservationEpoch;
            if (Volatile.Read(ref injected) == 1
                && processor.Diagnostics.Reconciliations >= reconciliations + 2
                && processor.CanReuseSessionObservation)
                break;
            await processor.WaitForContentObservationChangeAsync(observed, token);
        }
        processor.BeforeOverflowDrainForSmoke = null;
        Console.WriteLine("Overflow sentinel drained race recovered without unrelated event OK");

        // Terminal monitoring loss cannot be repaired by a one-off scan.
        var beforeFailure = processor.ContentObservationEpoch;
        var failed = processor.WaitForContentObservationChangeAsync(beforeFailure, token);
        processor.MarkContentObservationFailed();
        var failedEpoch = await failed;
        Require(failedEpoch > beforeFailure && !processor.CanReuseSessionObservation,
            "Terminal monitor loss did not revoke observation coverage.");
        processor.MarkContentObservationFailed();
        Require(processor.ContentObservationEpoch == failedEpoch,
            "Duplicate monitor loss caused a redundant epoch transition.");
        await processor.ReconcileNowAsync(cancellationToken: token);
        Require(!processor.CanReuseSessionObservation,
            "One-off reconciliation re-enabled permanently lost monitoring coverage.");
        Console.WriteLine("Observation coverage transitions OK");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class HeldProgress : IProgress<LibraryScanProgress>, IDisposable
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(false);

        public void Report(LibraryScanProgress value)
        {
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(30)))
                throw new InvalidOperationException("Reconciliation witness gate timed out.");
        }

        public void Dispose() => Release.Dispose();
    }
}
