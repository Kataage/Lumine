using System.Collections;
using System.Reflection;
using System.Text.Json;
using Avalonia.Threading;

namespace Lumine.Viewer.Benchmarks;

// Frozen #844 diagnostic bridge. Resolve metadata once; only read the exact
// descriptor and cache key under the existing lock. Never acquire a lease,
// update either LRU, enqueue a request, or invoke a product input.
internal sealed class FrozenBurstResidency
{
    internal static readonly long[] TargetIds = [31, 32, 33, 34, 35, 36];
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly IDictionary _descriptors;
    private readonly IDictionary _entries;
    private readonly object _gate;
    private readonly PropertyInfo _asset;
    private readonly PropertyInfo _cacheIdentity;

    internal FrozenBurstResidency(ThumbnailViewerControl control, ViewerSession session)
    {
        var descriptors = typeof(ThumbnailViewerControl).GetField("_warmPresentations", PrivateInstance);
        var descriptorType = descriptors?.FieldType.GenericTypeArguments.LastOrDefault();
        _asset = descriptorType?.GetProperty("Asset") ?? throw MissingLayout();
        _cacheIdentity = descriptorType?.GetProperty("CacheIdentity") ?? throw MissingLayout();
        _descriptors = descriptors?.GetValue(control) as IDictionary ?? throw MissingLayout();
        _entries = typeof(DecodedBitmapCache).GetField("_entries", PrivateInstance)
            ?.GetValue(session.BitmapCache) as IDictionary ?? throw MissingLayout();
        _gate = typeof(DecodedBitmapCache).GetField("_gate", PrivateInstance)
            ?.GetValue(session.BitmapCache) ?? throw MissingLayout();
    }

    internal Entry[] Snapshot()
    {
        Dispatcher.UIThread.VerifyAccess(); // descriptors are published on UI thread
        lock (_gate)
        {
            var entries = new Entry[TargetIds.Length];
            for (var i = 0; i < TargetIds.Length; i++)
            {
                long expectedId = TargetIds[i];
                var descriptor = _descriptors[expectedId - 1];
                if (descriptor is null)
                {
                    entries[i] = new Entry(expectedId, null, false, false);
                    continue;
                }
                var sourceId = (_asset.GetValue(descriptor) as ViewerAsset)?.Id;
                var key = _cacheIdentity.GetValue(descriptor) as string;
                if (sourceId != expectedId || string.IsNullOrEmpty(key))
                    throw new InvalidOperationException("Exact offscreen cache descriptor did not match asset ID.");
                entries[i] = new Entry(expectedId, sourceId, true, _entries.Contains(key));
            }
            return entries;
        }
    }

    private static InvalidOperationException MissingLayout() =>
        new("Frozen Viewer exact-residency diagnostic is incompatible with this source layout.");

    internal sealed record Entry(long Id, long? DescriptorId, bool HasDescriptor, bool HasBitmap);
}

// Independent of the built-in residency sampler. The optional diagnostic
// Viewer overlay is late-bound only if explicitly requested, so the baseline
// need not be instrumented or expose any new API.
internal sealed class OptionalBurstTileTrace
{
    private readonly ThumbnailViewerControl _viewer;
    private readonly MethodInfo _snapshot;

    internal OptionalBurstTileTrace(ThumbnailViewerControl viewer)
    {
        _viewer = viewer;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var enable = typeof(ThumbnailViewerControl).GetMethod("EnableExactTileTraceForDiagnostics", flags,
            binder: null, types: Type.EmptyTypes, modifiers: null);
        _snapshot = typeof(ThumbnailViewerControl).GetMethod("SnapshotExactTileTraceForDiagnostics", flags,
            binder: null, types: Type.EmptyTypes, modifiers: null)
            ?? throw TraceUnavailable();
        if (enable is null)
            throw TraceUnavailable();
        enable.Invoke(_viewer, null);
    }

    internal JsonElement Snapshot() => JsonSerializer.SerializeToElement(
        _snapshot.Invoke(_viewer, null) ?? throw TraceUnavailable());

    private static InvalidOperationException TraceUnavailable() =>
        new("Opt-in exact tile trace requested, but the Viewer diagnostics overlay is unavailable.");
}
