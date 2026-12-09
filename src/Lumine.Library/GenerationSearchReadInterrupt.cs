using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Lumine.Library;

// Scope MUST be declared after connection acquisition and before read
// commands/readers. Reverse disposal order joins cancellation callback
// before the connection can close or return to its pool. Never register
// for write transactions or use this with a shared/externally owned handle.
// https://www.sqlite.org/c3ref/interrupt.html
internal static class GenerationSearchReadInterrupt
{
    internal static CancellationTokenRegistration Register(
        SqliteConnection connection,AssetQuery query,CancellationToken token)
    {
        if((query.Generation is null&&query.GenerationCoverage is null&&query.SavedSearch is null&&query.AssignedTags is null)||!token.CanBeCanceled)
            return default;
        token.ThrowIfCancellationRequested();
        var handle=connection.Handle??throw new InvalidOperationException("Search connection not open.");
        // Capture the leased native handle on its owning thread; do not
        // access the managed connection concurrently in the callback.
        return token.UnsafeRegister(static state=>raw.sqlite3_interrupt((sqlite3)state!),handle);
    }
}
