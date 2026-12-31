using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Lumine.Viewer;

// UI bitmap assignment is measured, not a GPU/compositor-present fence.
// These diagnostics expose the stages causing an empty visible thumbnail.
// Count actual attached bitmap tiles intersecting the inner scroller's
// viewport. Row-index ranges can include virtualized or uninstantiated
// cells and cannot establish what is visually missing.
public readonly record struct ViewerViewportReadinessDiagnostics(
    int VisibleTiles,
    int UnreadyTiles);

// Diagnostic counts distinguish source warming, admission eligibility and
// actual decoded bitmap retention without changing foreground scheduling.
public readonly record struct ViewerLookaheadDiagnostics(
    long Scheduled,
    long CancelledBeforeCompletion,
    long SourcePrefetchCompleted,
    long EligibleForPredecode,
    long BitmapsPredecoded,
    long LastScheduledRow,
    long LastPredecodeStartIndex,
    int LastScheduledDirection);

public readonly record struct ViewerTileReadinessDiagnostics(
    long Started,
    long Ready,
    long ReadyFromBitmapCache,
    long CancelledBeforeReady,
    double MeanAttachToReadyMilliseconds,
    double MaxAttachToReadyMilliseconds,
    double MeanMetadataMilliseconds,
    double MeanThumbnailSourceMilliseconds,
    double MeanBitmapAcquireMilliseconds);

// Per-target timings use the exact realized tile, not aggregate values
// across dozens of unrelated tiles during a cold far seek (#536).
// Does not alter readiness or performance gate decisions.
public readonly record struct ViewerReadyTileTiming(
    long Index,
    bool WarmBitmap,
    double AttachToReadyMilliseconds,
    double MetadataMilliseconds,
    double ThumbnailSourceMilliseconds,
    double BitmapAcquireMilliseconds,
    ViewerThumbnailSourceTimings? SourceTimings = null,
    string? SourceFormat = null,
    long SourceRawPixels = 0,
    long SourceFileBytes = 0);

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The coalesced lookahead CTS is cancelled and disposed when the Viewer detaches or rebinds.")]
public sealed class ThumbnailViewerControl : UserControl
{
    private ViewerSession _session;
    private CancellationTokenSource? _observationCancellation;
    private Task? _observationTask;
    private bool _attachedForObservation;
    private readonly ListBox _rows;
    private readonly object _bitmapReleaseGate = new();
    private readonly HashSet<Task> _pendingBitmapReleases = [];
    private readonly List<DecodedBitmapLease> _unfencedBitmapLeases = [];
    private readonly Dictionary<long, WarmPresentation> _warmPresentations = [];
    private readonly LinkedList<long> _warmPresentationLru = [];
    private long _warmPresentationHits;
    private long _warmPresentationLookups;
    private long _warmPresentationMissingDescriptors;
    private long _warmPresentationBitmapUnavailable;
    private long _tileLoadsStarted;
    private long _tileLoadsReady;
    private long _tileLoadsReadyWarm;
    private long _tileLoadsCancelled;
    private double _totalReadyMilliseconds;
    private double _maxReadyMilliseconds;
    private double _totalMetadataMilliseconds;
    private double _totalThumbnailSourceMilliseconds;
    private double _totalBitmapAcquireMilliseconds;
    private Exception? _bitmapReleaseFailure;

    // Tile decode tasks extend beyond ViewerSession.GetThumbnailAsync:
    // they also acquire/decode Avalonia bitmaps. Dynamic Grid/List rebuilds
    // can detach a tile while that final stage is still completing, so shell
    // shutdown must drain these tasks as well as composition-fenced leases.
    private readonly object _tileLoadGate = new();
    private readonly HashSet<Task> _pendingTileLoads = [];
    // One coalesced viewport lookahead, not one speculative queue per
    // realized row. Fast scroll repeatedly supersedes the previous range.
    private CancellationTokenSource? _lookaheadCancellation;
    private Task? _lookaheadTask;
    private ViewerColdDisplayTrace? _coldDisplayProbe;
    // Monotonic admission timestamp distinguishes a seek's pending quiet
    // period from already-running I/O when genuine wheel input arrives.
    private long _lookaheadScheduledAt;
    private TimeSpan _lookaheadScheduledDelay;
    private long _lookaheadCancelled;
    private long _lookaheadSourcesComplete;
    private long _lookaheadPredecodeEligible;
    private long _lookaheadBitmapsPredecoded;
    private long _idleProgressiveRowsPrepared;
    private long _lateLookaheadAdmissionMissTarget = -1;
    private long _earlyNearestRowsAttempted;
    private long _lookaheadLastRow = -1;
    private long _lookaheadLastPredecodeStartIndex = -1;
    private int _lookaheadLastScheduledDirection = 1;
    // The sign of the last actual viewer scroll (forward = +1).
    // Wheel capture happens before virtualized rows are reattached.
    private int _lookaheadDirection = 1;
    private long _routedWheelEvents;
    private long _lookaheadScheduleCount;
    private long _lookaheadViewportEdgeReschedules;
    private int _lastLookaheadOffsetEdge = -1;
    private double _lastLookaheadScheduledOffsetY = double.NaN;
    // A solitary programmatic viewport seek gets the normal 48ms
    // coalescing window. A rapidly repeated series gets a longer quiet
    // window to avoid issuing speculative sources for discarded pages.
    // Monotonic timestamps make this independent of wall-clock changes.
    private long _lastFullViewportJumpTimestamp;
    private int _consecutiveFullViewportJumpCount;
    // A programmatic ScrollIntoView can attach rows before its scroller
    // Offset reflects the new position. Track explicit far seeks at the
    // call site so stale interim geometry cannot bypass coalescing.
    private long _lastFarProgrammaticSeekTimestamp;
    private long _pendingFarProgrammaticTargetIndex = -1;
    private int _consecutiveFarProgrammaticSeeks;
    private int _lastLookaheadOffsetDirection;
    private ScrollViewer? _galleryScrollViewer;
    private double _lastGalleryOffsetY;
    private Compositor? _compositor;
    private int _columns = 1;
    private readonly ViewerRangeSelection _selection = new();
    private long _selectedIndex = -1;
    private long _selectionAnchor = -1;
    private long _pendingFocusIndex = -1;
    private bool _pendingFocusLayoutSubscribed;
    private ViewerLayoutMode _layoutMode;
    private int _densityLevel;
    private double _viewportWidth = 1;

    private const double GridOuterPadding = 12;
    private const double GridCornerRadius = 10;

    // A memory-led viewport can decode >256 nearby tiles when the owner
    // raises the decoded Bitmap budget. Keeping only 256 index->bitmap
    // descriptors then makes already-resident bitmaps invisible to the
    // instant warm-tile path. Descriptors do NOT pin a Bitmap lease;
    // match their bounded horizon to the configured native entry count.
    private int WarmPresentationLimit =>
        ResolveWarmPresentationDescriptorLimitForSmoke(
            _session.Options.DecodedBitmapEntryLimit);

    internal int WarmPresentationDescriptorLimitForSmoke =>
        WarmPresentationLimit;

    internal static int ResolveWarmPresentationDescriptorLimitForSmoke(
        int decodedEntryLimit) =>
        (int)Math.Clamp((long)decodedEntryLimit * 2, 16, 8192);

    public ThumbnailViewerControl(
        ViewerSession session,
        ViewerLayoutMode layoutMode = ViewerLayoutMode.Grid,
        int densityLevel = 1)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));

        if (!Enum.IsDefined(layoutMode))
        {
            throw new ArgumentOutOfRangeException(nameof(layoutMode));
        }

        if (densityLevel is < 0 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(densityLevel));
        }

        _layoutMode = layoutMode;
        _densityLevel = densityLevel;

        Focusable = true;
        ClipToBounds = true;

        _rows = new ListBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectionMode = SelectionMode.Single,
            Padding = new Thickness(GridOuterPadding),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };

        Content = _rows;
        KeyDown += OnKeyDown;
        SizeChanged += OnSizeChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += (_, _) =>
        {
            _attachedForObservation = false;
            StopObservation();
            CancelLookahead();
            StopScrollTracking();
        };
        // Capture wheel direction before the ListBox's ScrollViewer
        // handles the event and triggers virtualized row attachments.
        AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnGalleryWheel,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        // An offset property subscription on the actual inner
        // ScrollViewer handles keyboard, scrollbar and touch changes.
        // A bubble-only listener on the outer UserControl can miss
        // template-created scrollers in headless/realized layouts.

        RebuildRows();
    }

    public long AssetCount => _session.Count;

    // Do not confuse benchmark mutations of ScrollViewer.Offset with
    // routed mouse-wheel input. The headless wheel probe asserts this
    // counter advances through Avalonia's actual input pipeline.
    public long RoutedWheelEventCount =>
        Interlocked.Read(ref _routedWheelEvents);

    // Positive is toward later rows; negative is toward earlier rows.
    // Unlike LastScheduledDirection, this reflects current input intent
    // even if no lookahead task was admitted due to viewport geometry.
    public int CurrentScrollIntentDirection => _lookaheadDirection;

    public long SelectedAssetIndex => _selectedIndex;

    public int SelectedAssetCount => _selection.Count;

    public IReadOnlyList<long> SelectedAssetIndices =>
        _selection.AsReadOnlyList();

    internal int SelectionRangeCount =>
        _selection.RangeCount;

    public int Columns => _columns;

    public ViewerLayoutMode LayoutMode =>
        _layoutMode;

    public int DensityLevel =>
        _densityLevel;

    public ViewerTileReadinessDiagnostics TileReadiness =>
        new(
            _tileLoadsStarted,
            _tileLoadsReady,
            _tileLoadsReadyWarm,
            _tileLoadsCancelled,
            _tileLoadsReady > 0
                ? _totalReadyMilliseconds / _tileLoadsReady
                : 0,
            _maxReadyMilliseconds,
            _tileLoadsReady > _tileLoadsReadyWarm
                ? _totalMetadataMilliseconds
                    / (_tileLoadsReady - _tileLoadsReadyWarm)
                : 0,
            _tileLoadsReady > _tileLoadsReadyWarm
                ? _totalThumbnailSourceMilliseconds
                    / (_tileLoadsReady - _tileLoadsReadyWarm)
                : 0,
            _tileLoadsReady > _tileLoadsReadyWarm
                ? _totalBitmapAcquireMilliseconds
                    / (_tileLoadsReady - _tileLoadsReadyWarm)
                : 0);

    private void RecordTileReady(
        long startedAt,
        bool warm,
        double metadataMilliseconds = 0,
        double thumbnailMilliseconds = 0,
        double bitmapMilliseconds = 0)
    {
        var total = Stopwatch.GetElapsedTime(startedAt)
            .TotalMilliseconds;
        _tileLoadsReady++;
        if (warm)
        {
            _tileLoadsReadyWarm++;
        }
        else
        {
            _totalMetadataMilliseconds += metadataMilliseconds;
            _totalThumbnailSourceMilliseconds += thumbnailMilliseconds;
            _totalBitmapAcquireMilliseconds += bitmapMilliseconds;
        }

        _totalReadyMilliseconds += total;
        _maxReadyMilliseconds = Math.Max(
            _maxReadyMilliseconds,
            total);
    }

    public double BottomOverlayInset =>
        Math.Max(
            0,
            _rows.Padding.Bottom
            - GridOuterPadding);

    public void SetBottomOverlayInset(
        double inset)
    {
        var next =
            Math.Max(
                0,
                inset);
        _rows.Padding =
            new Thickness(
                GridOuterPadding,
                GridOuterPadding,
                GridOuterPadding,
                GridOuterPadding + next);
    }

    public void PrepareForDetach()
    {
        // Terminal shell teardown must detach realized rows synchronously.
        // Relying only on visual-tree event delivery leaves a timing window
        // where tile decode/file work can outlive the owning window.
        StopObservation();
        CancelPendingAssetFocus();
        CancelLookahead();
        _rows.ItemsSource = null;
        _warmPresentations.Clear();
        _warmPresentationLru.Clear();
        ClearSelection();
    }

    public async Task PrepareForSessionRebindAsync()
    {
        StopObservation();
        CancelPendingAssetFocus();
        CancelLookahead();
        _rows.ItemsSource = null;
        _warmPresentations.Clear();
        _warmPresentationLru.Clear();
        await DrainBitmapReleasesAsync()
            .ConfigureAwait(true);
    }

    public void RebindSession(
        ViewerSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        StopObservation();
        _session = session;
        StartObservation();
        _selection.Clear();
        _selectedIndex = -1;
        _selectionAnchor = -1;
        _columns =
            CalculateColumns(
                Math.Max(1, _viewportWidth));
        RebuildRows();
    }

    public void RestoreSelection(
        IReadOnlyList<long> indices,
        long primaryIndex)
    {
        ArgumentNullException.ThrowIfNull(indices);

        _selection.Clear();

        foreach (var index in
                 indices
                     .Where(index =>
                         (ulong)index < (ulong)AssetCount)
                     .Distinct())
        {
            _selection.Toggle(index);
        }

        _selectedIndex =
            _selection.Contains(primaryIndex)
                ? primaryIndex
                : _selection.IsEmpty
                    ? -1
                    : indices.First(index =>
                        _selection.Contains(index));
        _selectionAnchor = _selectedIndex;

        SelectedAssetIndexChanged?.Invoke(
            this,
            _selectedIndex);
        PublishSelectionChanged();

        if (_selectedIndex >= 0)
        {
            ScrollToAsset(_selectedIndex);
        }
    }

    public void SetLayout(
        ViewerLayoutMode layoutMode,
        int densityLevel)
    {
        if (!Enum.IsDefined(layoutMode))
        {
            throw new ArgumentOutOfRangeException(nameof(layoutMode));
        }

        if (densityLevel is < 0 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(densityLevel));
        }

        if (_layoutMode == layoutMode
            && _densityLevel == densityLevel)
        {
            return;
        }

        var anchor =
            GetViewportAnchorAssetIndex();

        _layoutMode = layoutMode;
        _densityLevel = densityLevel;
        _columns =
            CalculateColumns(
                Math.Max(1, _viewportWidth));

        RebuildRows(anchor);
    }

    public int RealizedRowCount => _rows.GetRealizedContainers().Count();

    public int SelectedRealizedTileCount =>
        this.GetVisualDescendants()
            .OfType<ViewerTileControl>()
            .Count(static tile => tile.IsSelected);

    public long? FirstRealizedAssetIndex
    {
        get
        {
            var firstRow = GetFirstRealizedRowIndex();
            return firstRow >= 0
                ? checked((long)firstRow * _columns)
                : null;
        }
    }

    public long? FirstVisibleAssetIndex
    {
        get
        {
            var firstRow = GetFirstVisibleRowIndex();
            return firstRow >= 0
                ? checked((long)firstRow * _columns)
                : null;
        }
    }

    public long? LastVisibleAssetIndex
    {
        get
        {
            var lastRow = GetLastVisibleRowIndex();
            if (lastRow < 0)
            {
                return null;
            }

            return Math.Min(
                AssetCount - 1,
                checked(((long)lastRow + 1) * _columns - 1));
        }
    }

    public ViewerViewportReadinessDiagnostics ViewportReadiness
    {
        get
        {
            var scroller = _galleryScrollViewer
                ?? _rows.GetVisualDescendants()
                    .OfType<ScrollViewer>()
                    .FirstOrDefault();
            if (scroller is null)
            {
                return default;
            }

            var viewportWidth = scroller.Viewport.Width;
            var viewportHeight = scroller.Viewport.Height;
            if (viewportWidth <= 0 || viewportHeight <= 0)
            {
                return default;
            }

            var visible = 0;
            var unready = 0;
            foreach (var container in _rows.GetRealizedContainers())
            {
                foreach (var tile in container
                    .GetVisualDescendants()
                    .OfType<ViewerTileControl>())
                {
                    var origin = tile.TranslatePoint(default, scroller);
                    if (origin is not { } location
                        || location.Y + tile.Bounds.Height <= 0
                        || location.Y >= viewportHeight
                        || location.X + tile.Bounds.Width <= 0
                        || location.X >= viewportWidth)
                    {
                        continue;
                    }

                    visible++;
                    if (!tile.IsReady)
                    {
                        unready++;
                    }
                }
            }

            return new ViewerViewportReadinessDiagnostics(
                visible,
                unready);
        }
    }

    // Slow-path failure diagnostics only: never allocate per-tile strings
    // during the normal small-scroll readiness sampling loop.
    public string DescribeUnreadyVisibleTilesForDiagnostics()
    {
        var scroller = _galleryScrollViewer
            ?? _rows.GetVisualDescendants()
                .OfType<ScrollViewer>()
                .FirstOrDefault();
        if (scroller is null)
        {
            return "no-scrollviewer";
        }

        var details = new List<string>(8);
        foreach (var container in _rows.GetRealizedContainers())
        {
            foreach (var tile in container
                .GetVisualDescendants()
                .OfType<ViewerTileControl>())
            {
                var location = tile.TranslatePoint(default, scroller);
                if (location is not { } origin
                    || origin.Y + tile.Bounds.Height <= 0
                    || origin.Y >= scroller.Viewport.Height
                    || origin.X + tile.Bounds.Width <= 0
                    || origin.X >= scroller.Viewport.Width
                    || tile.IsReady)
                {
                    continue;
                }

                details.Add(
                    $"{tile.Index}:" +
                    (tile.IsFailed ? "failed" :
                        tile.IsLoadingForDiagnostics ? "loading" : "idle") +
                    $":{tile.FailureReason ?? "-"}");
                if (details.Count == 12)
                {
                    return string.Join(",", details) + ",...";
                }
            }
        }

        return details.Count == 0 ? "none" : string.Join(",", details);
    }

    // Diagnostic branch only: numeric observations, with no changes to
    // request timing, queue admission, or composition fencing.
    public void EnableColdDisplayProbeForDiagnostics(bool observeDraw)
    {
        Dispatcher.UIThread.VerifyAccess();
        _coldDisplayProbe = new ViewerColdDisplayTrace(observeDraw);
    }

    public object SnapshotColdDisplayEventsForDiagnostics() =>
        _coldDisplayProbe?.Snapshot() ?? throw new InvalidOperationException("Cold display trace not enabled.");

    public object SnapshotColdDisplayGeometryForDiagnostics(Visual root)
    {
        Dispatcher.UIThread.VerifyAccess();
        return this.GetVisualDescendants().OfType<ViewerTileControl>()
            .Where(tile => ViewerColdDisplayTrace.IsTarget(tile.Index))
            .Select(tile => tile.ColdDisplayGeometry(root)).ToArray();
    }

    public ViewerReadyTileTiming? GetReadyTileTiming(long index)
    {
        foreach (var tile in this.GetVisualDescendants()
                     .OfType<ViewerTileControl>())
        {
            if (tile.Index == index
                && tile.IsReady)
            {
                return tile.ReadyTimingForDiagnostics;
            }
        }

        return null;
    }

    public bool IsAssetReady(long index)
    {
        if ((ulong)index >= (ulong)AssetCount)
        {
            return false;
        }

        return this.GetVisualDescendants()
            .OfType<ViewerTileControl>()
            .Any(tile =>
                tile.Index == index
                && tile.IsReady);
    }

    public ViewerRuntimeDiagnostics Diagnostics => _session.Diagnostics;

    internal int WarmTileEntryCountForSmoke =>
        _warmPresentations.Count;

    internal long WarmTileHitCountForSmoke =>
        _warmPresentationHits;

    public ViewerWarmPresentationDiagnostics WarmPresentationDiagnostics =>
        new(
            _warmPresentationLookups,
            _warmPresentationHits,
            _warmPresentationMissingDescriptors,
            _warmPresentationBitmapUnavailable);

    internal bool IsAssetWarmForSmoke(long index) =>
        _warmPresentations.ContainsKey(index);

    // Exercise the real descriptor insertion/eviction policy without
    // performing redundant thumbnail file I/O or native Bitmap decodes.
    internal void RegisterWarmPresentationForSmoke(
        long index,
        ViewerAsset asset,
        ViewerThumbnail thumbnail) =>
        RememberWarmPresentation(index, asset, thumbnail);

    internal long? FirstWarmAssetIndexForSmoke =>
        _warmPresentationLru.First?.Value;

    public async Task<bool> EnsureAssetFocusTargetAsync(
        long index)
    {
        if ((ulong)index >= (ulong)AssetCount)
        {
            return false;
        }

        if (GetAssetFocusTarget(index) is not null)
        {
            return true;
        }

        var row =
            checked((int)(index / _columns));

        // ScrollIntoView requests realization, but Avalonia's virtualizing
        // presenter completes container creation during a subsequent layout
        // pass. Coordinate with that lifecycle explicitly instead of keeping
        // a stale Control reference or retrying Focus on a non-existent tile.
        _rows.ScrollIntoView(row);
        _rows.InvalidateMeasure();
        InvalidateMeasure();

        await Dispatcher.UIThread.InvokeAsync(
            () =>
            {
                _rows.ScrollIntoView(row);
                _rows.UpdateLayout();
                UpdateLayout();
            },
            DispatcherPriority.Loaded);

        if (GetAssetFocusTarget(index) is not null)
        {
            return true;
        }

        await Dispatcher.UIThread.InvokeAsync(
            () =>
            {
                _rows.ScrollIntoView(row);
                _rows.UpdateLayout();
                UpdateLayout();
            },
            DispatcherPriority.Render);

        return GetAssetFocusTarget(index) is not null;
    }

    public bool FocusAsset(long index)
    {
        if ((ulong)index >= (ulong)AssetCount)
        {
            return false;
        }

        _rows.ScrollIntoView(
            checked((int)(index / _columns)));
        _rows.UpdateLayout();
        UpdateLayout();

        var tile =
            GetAssetFocusTarget(index)
            as ViewerTileControl;
        return tile is not null
            && TryFocusTile(tile);
    }

    public void RestoreAssetFocus(long index)
    {
        CancelPendingAssetFocus();

        if ((ulong)index >= (ulong)AssetCount)
        {
            Focus(
                NavigationMethod.Unspecified,
                KeyModifiers.None);
            return;
        }

        if (FocusAsset(index))
        {
            return;
        }

        // ScrollIntoView requests realization, but Avalonia's virtualizing
        // panel can complete that work in a later layout pass. Keep the
        // semantic asset identity and finish focus restoration from layout /
        // tile-realization events rather than timing-based retries.
        _pendingFocusIndex = index;
        EnsurePendingFocusLayoutSubscription();

        Focus(
            NavigationMethod.Unspecified,
            KeyModifiers.None);

        _rows.ScrollIntoView(
            checked((int)(index / _columns)));
        _rows.UpdateLayout();
        UpdateLayout();

        TryCompletePendingAssetFocus();
    }

    private bool TryFocusTile(
        ViewerTileControl tile)
    {
        if (!tile.IsEffectivelyVisible
            || !tile.IsEffectivelyEnabled)
        {
            return false;
        }

        var focusManager =
            TopLevel.GetTopLevel(this)
                ?.FocusManager;
        return focusManager?.Focus(
                   tile,
                   NavigationMethod.Unspecified,
                   KeyModifiers.None)
               ?? tile.Focus(
                   NavigationMethod.Unspecified,
                   KeyModifiers.None);
    }

    private void EnsurePendingFocusLayoutSubscription()
    {
        if (_pendingFocusLayoutSubscribed)
        {
            return;
        }

        _rows.LayoutUpdated += OnPendingFocusLayoutUpdated;
        _pendingFocusLayoutSubscribed = true;
    }

    private void OnPendingFocusLayoutUpdated(
        object? sender,
        EventArgs e)
    {
        if (_pendingFocusIndex < 0)
        {
            RemovePendingFocusLayoutSubscription();
            return;
        }

        if (TryCompletePendingAssetFocus())
        {
            return;
        }

        // If the requested row was still outside the realized window during
        // this pass, keep it as the scroll target for the next real layout
        // pass. No delay/retry counter is involved.
        _rows.ScrollIntoView(
            checked((int)(_pendingFocusIndex / _columns)));
    }

    private bool TryCompletePendingAssetFocus()
    {
        if (_pendingFocusIndex < 0)
        {
            return false;
        }

        var tile =
            GetAssetFocusTarget(_pendingFocusIndex)
            as ViewerTileControl;
        if (tile is null
            || !TryFocusTile(tile))
        {
            return false;
        }

        CancelPendingAssetFocus();
        return true;
    }

    private void CompletePendingAssetFocus(
        ViewerTileControl tile)
    {
        if (_pendingFocusIndex != tile.Index
            || !TryFocusTile(tile))
        {
            return;
        }

        CancelPendingAssetFocus();
    }

    private void CancelPendingAssetFocus()
    {
        _pendingFocusIndex = -1;
        RemovePendingFocusLayoutSubscription();
    }

    private void RemovePendingFocusLayoutSubscription()
    {
        if (!_pendingFocusLayoutSubscribed)
        {
            return;
        }

        _rows.LayoutUpdated -= OnPendingFocusLayoutUpdated;
        _pendingFocusLayoutSubscribed = false;
    }


    public Control? GetAssetFocusTarget(long index) =>
        this.GetVisualDescendants()
            .OfType<ViewerTileControl>()
            .FirstOrDefault(
                item => item.Index == index);

    public bool IsAssetFocused(long index) =>
        this.GetVisualDescendants()
            .OfType<ViewerTileControl>()
            .Any(
                tile =>
                    tile.Index == index
                    && tile.IsFocused);


    internal ViewerTilePresentation
        GetRealizedTilePresentationForSmoke(
            long index)
    {
        var tile =
            this.GetVisualDescendants()
                .OfType<ViewerTileControl>()
                .FirstOrDefault(
                    item => item.Index == index)
            ?? throw new InvalidOperationException(
                $"Asset {index} is not realized.");

        return tile.GetPresentationForSmoke();
    }

    internal IReadOnlyList<ViewerTileActionGeometry>
        GetRealizedTileActionGeometryForSmoke(
            long index)
    {
        var tile =
            this.GetVisualDescendants()
                .OfType<ViewerTileControl>()
                .FirstOrDefault(
                    item => item.Index == index)
            ?? throw new InvalidOperationException(
                $"Asset {index} is not realized.");

        return tile.GetActionGeometryForSmoke();
    }

    internal bool IsRealizedTileFailedForSmoke(
        long index) =>
        FindRealizedTileForSmoke(index)?.IsFailed
        == true;

    internal string? GetRealizedTileFailureReasonForSmoke(
        long index) =>
        FindRealizedTileForSmoke(index)?.FailureReason;

    internal void RetryRealizedTileForSmoke(
        long index) =>
        (FindRealizedTileForSmoke(index)
         ?? throw new InvalidOperationException(
             $"Asset {index} is not realized."))
        .RetryForSmoke();

    private ViewerTileControl? FindRealizedTileForSmoke(
        long index) =>
        this.GetVisualDescendants()
            .OfType<ViewerTileControl>()
            .FirstOrDefault(
                item => item.Index == index);

    public event EventHandler<long>? SelectedAssetIndexChanged;

    public event EventHandler<ViewerSelectionSnapshot>? SelectionChanged;

    public event EventHandler<long>? AssetInvoked;

    public event EventHandler<long>? AssetDetailRequested;

    public event EventHandler<ViewerAssetContextRequestedEventArgs>?
        AssetContextRequested;

    public bool IsAssetSelected(long index) =>
        _selection.Contains(index);

    public void SelectAsset(
        long index,
        bool scrollIntoView = true,
        ViewerSelectionMode mode = ViewerSelectionMode.Replace)
    {
        if ((ulong)index >= (ulong)AssetCount)
        {
            return;
        }

        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        Focus();

        var previousPrimary = _selectedIndex;
        var changed = false;

        switch (mode)
        {
            case ViewerSelectionMode.Replace:
                changed =
                    _selection.SetSingle(index);
                _selectionAnchor = index;
                _selectedIndex = index;
                break;

            case ViewerSelectionMode.Toggle:
                var selectedAfterToggle =
                    _selection.Toggle(index);
                changed = true;
                _selectedIndex =
                    selectedAfterToggle
                        ? index
                        : _selection.IsEmpty
                            ? -1
                            : _selection.Max;
                _selectionAnchor = index;
                break;

            case ViewerSelectionMode.Range:
                var anchor =
                    (ulong)_selectionAnchor < (ulong)AssetCount
                        ? _selectionAnchor
                        : (ulong)_selectedIndex < (ulong)AssetCount
                            ? _selectedIndex
                            : index;
                var start = Math.Min(anchor, index);
                var end = Math.Max(anchor, index);

                changed =
                    _selection.SetRange(
                        start,
                        end);
                _selectedIndex = index;
                if (_selectionAnchor < 0)
                {
                    _selectionAnchor = anchor;
                }

                break;
        }

        if (previousPrimary != _selectedIndex)
        {
            SelectedAssetIndexChanged?.Invoke(
                this,
                _selectedIndex);
        }

        if (changed
            || previousPrimary != _selectedIndex)
        {
            PublishSelectionChanged();
        }

        if (scrollIntoView)
        {
            var row =
                checked((int)(index / _columns));
            _rows.ScrollIntoView(row);
        }
    }

    public void SelectAll()
    {
        if (AssetCount == 0)
        {
            ClearSelection();
            return;
        }

        _selection.SelectAll(
            AssetCount);

        _selectedIndex =
            _selectedIndex >= 0
                ? _selectedIndex
                : 0;
        _selectionAnchor =
            _selectionAnchor >= 0
                ? _selectionAnchor
                : 0;

        SelectedAssetIndexChanged?.Invoke(
            this,
            _selectedIndex);
        PublishSelectionChanged();
    }

    public void ClearSelection()
    {
        if (_selection.IsEmpty
            && _selectedIndex < 0)
        {
            return;
        }

        _selection.Clear();
        _selectedIndex = -1;
        _selectionAnchor = -1;
        SelectedAssetIndexChanged?.Invoke(
            this,
            -1);
        PublishSelectionChanged();
    }

    private void PublishSelectionChanged() =>
        SelectionChanged?.Invoke(
            this,
            new ViewerSelectionSnapshot(
                _selection.AsReadOnlyList(),
                _selectedIndex,
                _selectionAnchor));

    // #536: a direct far ScrollToAsset target is the user's requested
    // visible result. It must not wait behind every other ordinary
    // Foreground tile in ThumbnailPipeline's bounded worker queue.
    // Only that exact target is Interactive; normal wheel/nearby tiles
    // retain Foreground and background lookahead retains Background.
    internal ViewerThumbnailPriority GetTilePriorityForSmoke(long index) =>
        Volatile.Read(ref _pendingFarProgrammaticTargetIndex) == index
            ? ViewerThumbnailPriority.Interactive
            : ViewerThumbnailPriority.Foreground;

    public void ScrollToAsset(long index)
    {
        if ((ulong)index >= (ulong)AssetCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        var row = checked((int)(index / _columns));
        if (IsFarProgrammaticTargetForSmoke(
                GetFirstVisibleRowIndex(),
                GetLastVisibleRowIndex(),
                row))
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = _lastFarProgrammaticSeekTimestamp > 0
                ? Stopwatch.GetElapsedTime(
                    _lastFarProgrammaticSeekTimestamp, now)
                : TimeSpan.MaxValue;
            _consecutiveFarProgrammaticSeeks =
                CountConsecutiveViewportJumpsForSmoke(
                    _consecutiveFarProgrammaticSeeks, elapsed);
            _lastFarProgrammaticSeekTimestamp = now;
            Volatile.Write(ref _pendingFarProgrammaticTargetIndex, index);
            // Cancel speculative work immediately rather than allowing
            // an old 8/48ms timer to admit source requests before the
            // virtualized row attachments trigger a new schedule.
            CancelLookahead();
        }
        else
        {
            // Nearby programmatic navigation must not inherit a prior
            // burst's background debounce.
            _consecutiveFarProgrammaticSeeks = 0;
            _lastFarProgrammaticSeekTimestamp = 0;
            Volatile.Write(ref _pendingFarProgrammaticTargetIndex, -1);
        }

        _rows.ScrollIntoView(row);
    }

    public async Task DrainBitmapReleasesAsync()
    {
        while (true)
        {
            Task[] releases;
            Task[] loads;

            lock (_bitmapReleaseGate)
            {
                if (_bitmapReleaseFailure is not null)
                {
                    throw new InvalidOperationException(
                        "A thumbnail composition release failed.",
                        _bitmapReleaseFailure);
                }

                releases = [.. _pendingBitmapReleases];
            }

            lock (_tileLoadGate)
            {
                loads = [.. _pendingTileLoads];
            }

            if (releases.Length == 0
                && loads.Length == 0)
            {
                // A tile completion can schedule a composition-fenced release
                // while the first snapshots are being taken. Recheck both
                // sets before declaring the Viewer surface drained.
                lock (_bitmapReleaseGate)
                {
                    if (_pendingBitmapReleases.Count != 0)
                    {
                        continue;
                    }
                }

                lock (_tileLoadGate)
                {
                    if (_pendingTileLoads.Count == 0)
                    {
                        return;
                    }
                }

                continue;
            }

            await Task.WhenAll(
                    releases.Concat(loads))
                .ConfigureAwait(false);
        }
    }

    private void TrackTileLoad(Task load)
    {
        ArgumentNullException.ThrowIfNull(load);

        lock (_tileLoadGate)
        {
            _pendingTileLoads.Add(load);
        }

        _ = ObserveTileLoadAsync(load);
    }

    private async Task ObserveTileLoadAsync(Task load)
    {
        try
        {
            await load.ConfigureAwait(false);
        }
        catch
        {
            // LoadAsync reports expected tile failures through ViewerSession.
            // The observer owns lifecycle bookkeeping only.
        }
        finally
        {
            lock (_tileLoadGate)
            {
                _pendingTileLoads.Remove(load);
            }
        }
    }

    private void OnAttachedToVisualTree(
        object? sender,
        VisualTreeAttachmentEventArgs e)
    {
        _compositor =
            ElementComposition.GetElementVisual(this)?.Compositor
            ?? _compositor;
        _attachedForObservation = true;
        StartObservation();
    }

    private void StartObservation()
    {
        if (!_attachedForObservation || !_session.CanObserveChanges
            || _observationCancellation is not null
            || _session.ObservationEpoch is not long epoch)
            return;

        var cancellation = new CancellationTokenSource();
        _observationCancellation = cancellation;
        _observationTask = ObserveSessionEpochAsync(_session, epoch, cancellation.Token);
        // Attachment may race an already advanced epoch. Only the existing
        // stale descriptors/attached children need retirement on this edge.
        InvalidateObservedPresentations(_session, cancelLookahead: false);
    }

    private void StopObservation()
    {
        if (_observationCancellation is not { } cancellation
            || _observationTask is not { } task)
            return;

        _observationCancellation = null;
        _observationTask = null;
        cancellation.Cancel();
        TrackTileLoad(RetireObservationAsync(task, cancellation));
    }

    private static async Task RetireObservationAsync(Task task, CancellationTokenSource cancellation)
    {
        try { await task.ConfigureAwait(false); }
        finally { cancellation.Dispose(); }
    }

    private async Task ObserveSessionEpochAsync(ViewerSession session, long epoch, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                epoch = await session.WaitForObservationChangeAsync(epoch, token).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!token.IsCancellationRequested && ReferenceEquals(_session, session))
                    {
                        epoch = session.ObservationEpoch ?? epoch;
                        InvalidateObservedPresentations(session);
                    }
                });
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private void InvalidateObservedPresentations(ViewerSession session, bool cancelLookahead = true)
    {
        if (cancelLookahead) CancelLookahead();
        foreach (var pair in _warmPresentations.ToArray())
        {
            if (!session.IsObservationCurrent(pair.Value.SessionObservationEpoch))
            {
                _warmPresentations.Remove(pair.Key);
                _warmPresentationLru.Remove(pair.Value.Node);
            }
        }

        foreach (var tile in this.GetVisualDescendants().OfType<ViewerTileControl>().ToArray())
            tile.InvalidateObservation(session);
    }

    private void RememberWarmPresentation(
        long index,
        ViewerAsset asset,
        ViewerThumbnail thumbnail)
    {
        if (!_session.IsObservationCurrent(thumbnail.SessionObservationEpoch)) return;
        if (thumbnail.SourceUnavailable)
        {
            if (_warmPresentations.Remove(index, out var unverified))
                _warmPresentationLru.Remove(unverified.Node);
            return;
        }
        var cacheIdentity = _session.BitmapCache
            .ResolveWarmCacheIdentity(thumbnail);
        if (cacheIdentity is null)
        {
            return;
        }

        if (_warmPresentations.Remove(
                index,
                out var previous))
        {
            _warmPresentationLru.Remove(
                previous.Node);
        }

        var node =
            _warmPresentationLru.AddLast(
                index);
        _warmPresentations[index] =
            new WarmPresentation(
                asset,
                cacheIdentity,
                node,
                thumbnail.SessionObservationEpoch);

        while (_warmPresentations.Count
               > WarmPresentationLimit)
        {
            var oldest =
                _warmPresentationLru.First;
            if (oldest is null)
            {
                break;
            }

            _warmPresentationLru.RemoveFirst();
            _warmPresentations.Remove(
                oldest.Value);
        }
    }

    private void UpdateWarmPresentationAsset(
        long index,
        ViewerAsset asset)
    {
        if (!_warmPresentations.TryGetValue(
                index,
                out var existing))
        {
            return;
        }

        if (!SameSource(existing.Asset, asset) || !_session.IsObservationCurrent(existing.SessionObservationEpoch))
        {
            _warmPresentations.Remove(index);
            _warmPresentationLru.Remove(existing.Node);
            return;
        }

        _warmPresentations[index] =
            existing with
            {
                Asset = asset
            };
    }

    private static bool SameSource(ViewerAsset a, ViewerAsset b) =>
        a.Id == b.Id && a.SourceRevision == b.SourceRevision && a.FileSize == b.FileSize
        && a.ModifiedAtUtcTicks == b.ModifiedAtUtcTicks && a.RelativePath == b.RelativePath;

    private bool TryAcquireWarmPresentation(
        long index,
        out ViewerAsset asset,
        out DecodedBitmapLease lease,
        out long? observationEpoch)
    {
        observationEpoch = null;
        asset = null!;
        lease = null!;
        _warmPresentationLookups++;

        if (!_warmPresentations.TryGetValue(
                index,
                out var existing))
        {
            _warmPresentationMissingDescriptors++;
            return false;
        }

        if (!_session.IsObservationCurrent(existing.SessionObservationEpoch))
        {
            _warmPresentationMissingDescriptors++;
            _warmPresentations.Remove(index);
            _warmPresentationLru.Remove(existing.Node);
            return false;
        }

        if (!_session.BitmapCache.TryAcquireExistingByCacheIdentity(
                existing.CacheIdentity,
                out var acquired)
            || acquired is null)
        {
            // The descriptor was present, but its Bitmap lease was
            // unavailable (possibly evicted by the bounded cache).
            _warmPresentationBitmapUnavailable++;
            _warmPresentations.Remove(index);
            _warmPresentationLru.Remove(
                existing.Node);
            return false;
        }

        _warmPresentationLru.Remove(
            existing.Node);
        var node =
            _warmPresentationLru.AddLast(
                index);
        _warmPresentations[index] =
            existing with
            {
                Node = node
            };

        if (!_session.IsObservationCurrent(existing.SessionObservationEpoch))
        {
            _warmPresentationMissingDescriptors++;
            acquired.Dispose();
            _warmPresentations.Remove(index);
            _warmPresentationLru.Remove(node);
            return false;
        }
        _warmPresentationHits++;
        observationEpoch = existing.SessionObservationEpoch;
        asset = existing.Asset;
        lease = acquired;
        return true;
    }

    private void ReleaseBitmapLeaseAfterComposition(
        DecodedBitmapLease lease)
    {
        var compositor = _compositor;
        if (compositor is null)
        {
            lease.Dispose();
            return;
        }

        Task release;
        try
        {
            var batch =
                compositor.RequestCompositionBatchCommitAsync();
            release =
                DisposeBitmapLeaseAfterAsync(
                    lease,
                    batch.Rendered);
        }
        catch (Exception exception)
        {
            lock (_bitmapReleaseGate)
            {
                _bitmapReleaseFailure ??= exception;
                _unfencedBitmapLeases.Add(lease);
            }

            return;
        }

        lock (_bitmapReleaseGate)
        {
            _pendingBitmapReleases.Add(release);
        }

        _ = ObserveBitmapReleaseAsync(release);
    }

    private async Task ObserveBitmapReleaseAsync(Task release)
    {
        try
        {
            await release.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            lock (_bitmapReleaseGate)
            {
                _bitmapReleaseFailure ??= exception;
            }
        }
        finally
        {
            lock (_bitmapReleaseGate)
            {
                _pendingBitmapReleases.Remove(release);
            }
        }
    }

    private async Task DisposeBitmapLeaseAfterAsync(
        DecodedBitmapLease lease,
        Task compositionRendered)
    {
        try
        {
            await compositionRendered.ConfigureAwait(false);

            // CompositionBatch.Rendered may complete synchronously on the
            // render loop. Avalonia/Skia bitmap disposal belongs on the UI
            // dispatcher, matching ViewerOriginalBitmap's release contract.
            await Dispatcher.UIThread.InvokeAsync(
                lease.Dispose);
        }
        catch (Exception exception)
        {
            lock (_bitmapReleaseGate)
            {
                _bitmapReleaseFailure ??= exception;
                _unfencedBitmapLeases.Add(lease);
            }

            throw;
        }
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var width = Math.Max(1, e.NewSize.Width);
        var previousWidth = _viewportWidth;
        _viewportWidth = width;

        var columns =
            CalculateColumns(width);
        var listWidthChanged =
            _layoutMode == ViewerLayoutMode.List
            && Math.Abs(previousWidth - width) >= 1;

        if (columns == _columns
            && !listWidthChanged)
        {
            return;
        }

        var anchorAssetIndex =
            GetViewportAnchorAssetIndex();
        _columns = columns;
        RebuildRows(anchorAssetIndex);
    }

    private int CalculateColumns(double width)
    {
        if (_layoutMode == ViewerLayoutMode.List)
        {
            return 1;
        }

        var availableWidth =
            Math.Max(
                1,
                width - (GridOuterPadding * 2));
        var tileWidth =
            GetTileWidth();
        var cellWidth =
            tileWidth
            + _session.Options.TileSpacing;
        return Math.Max(
            1,
            (int)Math.Floor(
                (availableWidth + _session.Options.TileSpacing)
                / cellWidth));
    }

    private double GetTileWidth() =>
        _layoutMode == ViewerLayoutMode.List
            ? Math.Max(
                320,
                _viewportWidth - (GridOuterPadding * 2))
            : _densityLevel switch
            {
                0 => 120,
                1 => _session.Options.TileWidth,
                2 => 260,
                _ => throw new ArgumentOutOfRangeException()
            };

    private double GetTileHeight() =>
        _layoutMode == ViewerLayoutMode.List
            ? _densityLevel switch
            {
                0 => 60,
                1 => 68,
                2 => 82,
                _ => throw new ArgumentOutOfRangeException()
            }
            : _densityLevel switch
            {
                0 => 120,
                1 => _session.Options.TileHeight,
                2 => 260,
                _ => throw new ArgumentOutOfRangeException()
            };

    private long? GetViewportAnchorAssetIndex()
    {
        var firstVisibleRow = GetFirstVisibleRowIndex();
        if (firstVisibleRow >= 0)
        {
            return checked((long)firstVisibleRow * _columns);
        }

        var firstRealizedRow = GetFirstRealizedRowIndex();
        if (firstRealizedRow >= 0)
        {
            return checked((long)firstRealizedRow * _columns);
        }

        return _selectedIndex >= 0
            ? _selectedIndex
            : null;
    }

    private int GetFirstVisibleRowIndex()
    {
        var viewportHeight = _rows.Bounds.Height;
        var bestIndex = -1;
        var bestTop = double.PositiveInfinity;

        foreach (var container in _rows.GetRealizedContainers())
        {
            var index = _rows.IndexFromContainer(container);
            if (index < 0)
            {
                continue;
            }

            var origin = container.TranslatePoint(default, _rows);
            if (origin is not { } point)
            {
                continue;
            }

            var top = point.Y;
            var bottom = top + container.Bounds.Height;
            if (bottom <= 0 || top >= viewportHeight)
            {
                continue;
            }

            if (top < bestTop)
            {
                bestTop = top;
                bestIndex = index;
            }
        }

        return bestIndex;
    }

    private int GetLastVisibleRowIndex()
    {
        var viewportHeight = _rows.Bounds.Height;
        var bestIndex = -1;
        var bestBottom = double.NegativeInfinity;

        foreach (var container in _rows.GetRealizedContainers())
        {
            var index = _rows.IndexFromContainer(container);
            if (index < 0)
            {
                continue;
            }

            var origin = container.TranslatePoint(default, _rows);
            if (origin is not { } point)
            {
                continue;
            }

            var top = point.Y;
            var bottom = top + container.Bounds.Height;
            if (bottom <= 0 || top >= viewportHeight)
            {
                continue;
            }

            if (bottom > bestBottom)
            {
                bestBottom = bottom;
                bestIndex = index;
            }
        }

        return bestIndex;
    }

    private int GetFirstRealizedRowIndex() =>
        _rows.GetRealizedContainers()
            .Select(_rows.IndexFromContainer)
            .Where(static index => index >= 0)
            .DefaultIfEmpty(-1)
            .Min();

    private void RebuildRows(long? anchorAssetIndex = null)
    {
        // #634: changing Grid density rebinds every virtual row, not just
        // its visual size. Stop work planned for the OLD row geometry
        // before detaching those tiles, otherwise stale speculative reads
        // compete with the newly visible density's Foreground requests.
        // Keep the existing decoded-bitmap/warm presentation caches intact.
        CancelLookahead();
        _lastFarProgrammaticSeekTimestamp = 0;
        Volatile.Write(ref _pendingFarProgrammaticTargetIndex, -1);
        _consecutiveFarProgrammaticSeeks = 0;
        _lastFullViewportJumpTimestamp = 0;
        _consecutiveFullViewportJumpCount = 0;
        _lastLookaheadScheduledOffsetY = double.NaN;
        _lastLookaheadOffsetEdge = -1;
        _lastLookaheadOffsetDirection = 0;
        _rows.ItemsSource = new VirtualRowIndexList(AssetCount, _columns);
        var tileWidth = GetTileWidth();
        var tileHeight = GetTileHeight();

        _rows.ItemTemplate = new FuncDataTemplate<long>(
            (rowIndex, _) => new ViewerRowControl(
                this,
                _session,
                rowIndex,
                _columns,
                _layoutMode,
                tileWidth,
                tileHeight),
            supportsRecycling: false);

        if (anchorAssetIndex is { } anchor
            && AssetCount > 0)
        {
            var clamped = Math.Clamp(anchor, 0, AssetCount - 1);
            var row = checked((int)(clamped / _columns));

            Dispatcher.UIThread.Post(
                () => _rows.ScrollIntoView(row),
                DispatcherPriority.Loaded);
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        if (e.Key == Key.Escape
            && e.KeyModifiers == KeyModifiers.None)
        {
            ClearSelection();
            e.Handled = true;
            return;
        }

        if (_selectedIndex >= 0
            && e.KeyModifiers == KeyModifiers.None
            && e.Key is Key.Enter or Key.Space)
        {
            AssetInvoked?.Invoke(
                this,
                _selectedIndex);
            e.Handled = true;
            return;
        }

        if (_selectedIndex >= 0
            && e.Key == Key.I
            && e.KeyModifiers == KeyModifiers.None)
        {
            AssetDetailRequested?.Invoke(
                this,
                _selectedIndex);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.A
            && e.KeyModifiers == KeyModifiers.Control)
        {
            SelectAll();
            e.Handled = true;
            return;
        }

        if (AssetCount == 0)
        {
            return;
        }

        long next;
        if (_selectedIndex < 0)
        {
            next = e.Key switch
            {
                Key.Left or Key.Right or Key.Up or Key.Down or Key.Home => 0,
                Key.End => AssetCount - 1,
                _ => -1
            };

            if (next < 0)
            {
                return;
            }
        }
        else
        {
            next = e.Key switch
            {
                Key.Left => _selectedIndex - 1,
                Key.Right => _selectedIndex + 1,
                Key.Up => _selectedIndex - _columns,
                Key.Down => _selectedIndex + _columns,
                Key.Home => 0,
                Key.End => AssetCount - 1,
                _ => _selectedIndex
            };
        }

        next = Math.Clamp(
            next,
            0,
            AssetCount - 1);

        if (next == _selectedIndex)
        {
            return;
        }

        var mode =
            e.KeyModifiers.HasFlag(
                KeyModifiers.Shift)
                ? ViewerSelectionMode.Range
                : ViewerSelectionMode.Replace;

        SelectAsset(
            next,
            mode: mode);
        e.Handled = true;
    }

    internal int LookaheadDirectionForSmoke =>
        _lookaheadDirection;

    internal bool IsScrollTrackingAttachedForSmoke =>
        _galleryScrollViewer is not null;

    internal long LookaheadScheduleCountForSmoke =>
        _lookaheadScheduleCount;

    internal long LookaheadViewportEdgeReschedulesForSmoke =>
        _lookaheadViewportEdgeReschedules;

    internal int LastLookaheadOffsetEdgeForSmoke =>
        _lastLookaheadOffsetEdge;

    internal int LastLookaheadOffsetDirectionForSmoke =>
        _lastLookaheadOffsetDirection;

    internal long IdleProgressiveRowsPreparedForSmoke =>
        Interlocked.Read(ref _idleProgressiveRowsPrepared);

    internal long LateLookaheadAdmissionMissTargetForSmoke =>
        Interlocked.Read(ref _lateLookaheadAdmissionMissTarget);

    internal long EarlyNearestRowsAttemptedForSmoke =>
        Interlocked.Read(ref _earlyNearestRowsAttempted);

    public ViewerLookaheadDiagnostics LookaheadDiagnostics =>
        new(
            _lookaheadScheduleCount,
            Interlocked.Read(ref _lookaheadCancelled),
            Interlocked.Read(ref _lookaheadSourcesComplete),
            Interlocked.Read(ref _lookaheadPredecodeEligible),
            Interlocked.Read(ref _lookaheadBitmapsPredecoded),
            Interlocked.Read(ref _lookaheadLastRow),
            Interlocked.Read(ref _lookaheadLastPredecodeStartIndex),
            Volatile.Read(ref _lookaheadLastScheduledDirection));

    // Use actual visible viewport boundaries, not a newly attached
    // virtualized row: the previous row can already be visible after
    // an upward ScrollIntoView jump.
    internal static (long BeforeRow, long AfterRow)
        ResolveOffscreenLookaheadRowsForSmoke(
            long attachedRow,
            int firstVisibleRow,
            int lastVisibleRow) =>
        (
            firstVisibleRow >= 0
                ? (long)firstVisibleRow - 1
                : attachedRow - 1,
            lastVisibleRow >= 0
                ? (long)lastVisibleRow + 1
                : attachedRow + 1
        );

    // Resolve only the decoded-presentation heading. The last real
    // input, source-range policy and scheduler coalescing stay unchanged.
    // When the intent points past a library edge, every later ordinal
    // must continue away from the viewport on the available side.
    internal static (long PreferredRow, long OppositeRow, int Heading)
        ResolveBitmapLookaheadHeadingForSmoke(
            long beforeRow, long afterRow, long totalRows, int direction)
    {
        var preferred = direction < 0 ? beforeRow : afterRow;
        var opposite = direction < 0 ? afterRow : beforeRow;
        if ((ulong)preferred < (ulong)totalRows)
        {
            return (preferred, opposite, direction);
        }

        return (ulong)opposite < (ulong)totalRows
            ? (opposite, -1, -direction)
            : (-1, -1, direction);
    }

    // No negative or beyond-end ordinal enters either decode phase. The
    // caller still separately clamps the tile count of a partial last row.
    internal static long ResolveBitmapLookaheadRowForSmoke(
        long anchor, int ordinal, int heading, long totalRows)
    {
        if ((ulong)anchor >= (ulong)totalRows)
        {
            return -1;
        }

        var row = anchor + (long)ordinal * heading;
        return (ulong)row < (ulong)totalRows ? row : -1;
    }

    // Preserve the exact original bounded source request range while
    // advancing the immediately adjacent row ahead of distant prefetch.
    // In the reverse direction the nearest row is the range's tail.
    internal static (long NearStart, int NearCount,
        long FarStart, int FarCount) SplitLookaheadRangeForSmoke(
            long startIndex,
            int count,
            int columns,
            bool beforeViewport)
    {
        var nearCount = Math.Min(count, columns);
        var farCount = count - nearCount;
        return beforeViewport
            ? (checked(startIndex + farCount),
                nearCount,
                startIndex,
                farCount)
            : (startIndex,
                nearCount,
                checked(startIndex + nearCount),
                farCount);
    }

    // #634: when background permits are scarce, source requests for the
    // next likely scroll direction must enter the bounded queue BEFORE
    // the reverse neighbor. Starting the reverse PrefetchAsync first can
    // occupy both slots with 16+MP PNG decodes and starve the next row.
    internal static (
        long PreferredStart, int PreferredCount,
        long OppositeStart, int OppositeCount)
        ResolvePreferredNearSourceFirstForSmoke(
            int direction,
            long beforeStart, int beforeCount,
            long afterStart, int afterCount) =>
        direction < 0
            ? (beforeStart, beforeCount, afterStart, afterCount)
            : (afterStart, afterCount, beforeStart, beforeCount);

    // A newly mounted/rearranged viewport can momentarily report
    // an earlier edge than a row-attachment scheduler already targeted.
    // Refresh only for *progress* in the current scroll direction,
    // never for reverse/layout jitter or repeated offsets in one row.
    internal static bool ShouldRefreshViewportEdgeForSmoke(
        int direction,
        int visibleEdge,
        int lastScheduledEdge,
        int lastScheduledDirection) =>
        visibleEdge >= 0
        && (lastScheduledEdge < 0
            || direction != lastScheduledDirection
            || (direction < 0
                ? visibleEdge < lastScheduledEdge
                : visibleEdge > lastScheduledEdge));

    private void OnGalleryWheel(
        object? sender,
        PointerWheelEventArgs e)
    {
        // A physical wheel tick interrupts the quiet period of a prior
        // programmatic far seek. If direction stays the same, the normal
        // direction-change path would leave a 48/96ms task asleep, even
        // though the user is now actively browsing.
        var wheelDelta = -e.Delta.Y;
        var directionChanges = Math.Abs(wheelDelta) > 0.01
            && Math.Sign(wheelDelta) != _lookaheadDirection;
        var elapsed = _lookaheadScheduledAt > 0
            ? Stopwatch.GetElapsedTime(_lookaheadScheduledAt)
            : TimeSpan.MaxValue;
        var resumePendingSeek =
            ShouldResumeDelayedSeekForWheelForSmoke(
                _lookaheadTask is { IsCompleted: false },
                _lookaheadScheduledDelay,
                elapsed,
                _session.Options.PrefetchDelay,
                wheelDelta,
                directionChanges);

        // Wheel intent is not another seek, even if its routed event is
        // delivered before the inner ScrollViewer updates its offset.
        _consecutiveFarProgrammaticSeeks = 0;
        _lastFarProgrammaticSeekTimestamp = 0;
        Volatile.Write(ref _pendingFarProgrammaticTargetIndex, -1);
        _consecutiveFullViewportJumpCount = 0;
        _lastFullViewportJumpTimestamp = 0;
        _lastLookaheadScheduledOffsetY =
            _galleryScrollViewer?.Offset.Y ?? double.NaN;
        Interlocked.Increment(ref _routedWheelEvents);
        SetLookaheadDirection(wheelDelta);

        if (!resumePendingSeek)
        {
            return;
        }

        // Only same-direction input needs intervention: a reversal already
        // supersedes the old task in SetLookaheadDirection. Do not create
        // another queue, expand the row range, or change decode budgets.
        var edge = _lookaheadDirection < 0
            ? GetFirstVisibleRowIndex()
            : GetLastVisibleRowIndex();
        if (edge >= 0)
        {
            CancelLookahead();
            ScheduleLookahead(edge, _columns);
        }
    }

    private void EnsureScrollTracking()
    {
        if (_galleryScrollViewer is not null)
        {
            return;
        }

        var scroller = _rows.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .FirstOrDefault();
        if (scroller is null)
        {
            return;
        }

        _galleryScrollViewer = scroller;
        _lastGalleryOffsetY = scroller.Offset.Y;
        scroller.PropertyChanged += OnGalleryOffsetChanged;
    }

    private void StopScrollTracking()
    {
        if (_galleryScrollViewer is { } scroller)
        {
            scroller.PropertyChanged -= OnGalleryOffsetChanged;
            _galleryScrollViewer = null;
            _lastFarProgrammaticSeekTimestamp = 0;
            Volatile.Write(ref _pendingFarProgrammaticTargetIndex, -1);
            _consecutiveFarProgrammaticSeeks = 0;
            _lastFullViewportJumpTimestamp = 0;
            _consecutiveFullViewportJumpCount = 0;
            _lastLookaheadScheduledOffsetY = double.NaN;
            _lastLookaheadOffsetEdge = -1;
            _lastLookaheadOffsetDirection = 0;
        }
    }

    private void OnGalleryOffsetChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != ScrollViewer.OffsetProperty
            || sender is not ScrollViewer scroller)
        {
            return;
        }

        var next = scroller.Offset.Y;
        var delta = next - _lastGalleryOffsetY;
        _lastGalleryOffsetY = next;
        var previousDirection = _lookaheadDirection;
        SetLookaheadDirection(delta);

        // Direction changes already schedule lookahead above. But a
        // continued same-direction scroll can move the visible boundary
        // through pre-realized rows without attaching any new row.
        // Schedule exactly once per newly observed viewport edge;
        // otherwise small pixel deltas would churn background requests.
        if (Math.Abs(delta) <= 0.01
            || previousDirection != _lookaheadDirection)
        {
            return;
        }

        var visibleEdge = _lookaheadDirection < 0
            ? GetFirstVisibleRowIndex()
            : GetLastVisibleRowIndex();
        if (!ShouldRefreshViewportEdgeForSmoke(
                _lookaheadDirection,
                visibleEdge,
                _lastLookaheadOffsetEdge,
                _lastLookaheadOffsetDirection))
        {
            return;
        }

        _lookaheadViewportEdgeReschedules++;
        ScheduleLookahead(visibleEdge, _columns);
    }

    private void SetLookaheadDirection(double deltaY)
    {
        var next = deltaY > 0.01
            ? 1
            : deltaY < -0.01
                ? -1
                : _lookaheadDirection;
        if (next == _lookaheadDirection)
        {
            return;
        }

        _lookaheadDirection = next;
        // A small reverse scroll can stay within the same set of
        // realized rows. A pure row-attached scheduler would never
        // reschedule upward warmup in that case.
        var nearestVisible = next < 0
            ? GetFirstVisibleRowIndex()
            : GetLastVisibleRowIndex();
        if (nearestVisible >= 0)
        {
            ScheduleLookahead(nearestVisible, _columns);
        }
    }

    private void CancelLookahead()
    {
        if (_lookaheadTask is { IsCompleted: false })
        {
            Interlocked.Increment(ref _lookaheadCancelled);
        }

        _lookaheadCancellation?.Cancel();
        _lookaheadCancellation?.Dispose();
        _lookaheadCancellation = null;
        _lookaheadTask = null;
    }

    // Virtualized row attachments frequently repeat after offset-driven
    // schedules have already targeted the SAME visible edge. Restarting
    // the same task cancels useful background work and can create a new
    // thumbnail source request for an identical neighbor. Preserve the
    // first task (including an already-completed warm cache) unless the
    // actual visible boundary or direction changed. With no visible
    // geometry yet, allow the attached-row fallback to be superseded.
    internal static int? ResolveCoveredLookaheadEdgeForSmoke(
        int first,
        int last,
        int direction,
        bool ordinaryPlan,
        bool currentPlan) =>
        ordinaryPlan
        && currentPlan
        && first >= 0
        && last >= first
        && direction is -1 or 1
            ? direction < 0 ? first : last
            : null;

    internal static bool ShouldReuseScheduledLookaheadForSmoke(
        bool hasScheduledTask,
        int visibleEdge,
        int direction,
        int lastEdge,
        int lastDirection) =>
        hasScheduledTask
        && visibleEdge >= 0
        && visibleEdge == lastEdge
        && direction == lastDirection;

    // A seek debounce only applies while the quiet-period timer is still
    // running. Completed lookahead and ordinary same-direction wheel input
    // must not restart otherwise valid speculative bitmap/source work.
    internal static bool ShouldResumeDelayedSeekForWheelForSmoke(
        bool pendingTask,
        TimeSpan scheduledDelay,
        TimeSpan elapsed,
        TimeSpan normalDelay,
        double wheelDelta,
        bool directionChanges) =>
        pendingTask
        && !directionChanges
        && double.IsFinite(wheelDelta)
        && Math.Abs(wheelDelta) > 0.01
        && scheduledDelay > normalDelay
        && elapsed >= TimeSpan.Zero
        && elapsed < scheduledDelay;

    // Large random seeks are unlike a 50px wheel notch: speculative
    // neighbors at each short-lived intermediate viewport should wait
    // for a brief quiet period. Foreground tile work is unaffected.
    // The normal 8ms/default delay remains exact for small scrolling.
    internal static bool IsFullViewportJumpForSmoke(
        double offsetChange,
        double viewportHeight) =>
        viewportHeight > 0
        && double.IsFinite(viewportHeight)
        && double.IsFinite(offsetChange)
        && Math.Abs(offsetChange) >= viewportHeight;

    internal static TimeSpan LookaheadDelayForScrollForSmoke(
        TimeSpan normalDelay,
        double offsetChange,
        double viewportHeight,
        int consecutiveFullViewportJumps = 1) =>
        IsFullViewportJumpForSmoke(offsetChange, viewportHeight)
            ? TimeSpan.FromMilliseconds(
                Math.Max(
                    normalDelay.TotalMilliseconds,
                    consecutiveFullViewportJumps >= 2 ? 96 : 48))
            : normalDelay;

    internal static bool IsFarProgrammaticTargetForSmoke(
        int firstVisibleRow,
        int lastVisibleRow,
        int targetRow)
    {
        if (targetRow < 0
            || firstVisibleRow < 0
            || lastVisibleRow < firstVisibleRow)
        {
            return false;
        }

        var visibleRows = (long)lastVisibleRow - firstVisibleRow + 1;
        return targetRow < (long)firstVisibleRow - visibleRows
            || targetRow > (long)lastVisibleRow + visibleRows;
    }

    internal static TimeSpan ProgrammaticSeekLookaheadDelayForSmoke(
        TimeSpan baseDelay,
        int consecutiveFarSeeks)
    {
        if (consecutiveFarSeeks <= 0)
        {
            return baseDelay;
        }

        var floor = consecutiveFarSeeks >= 2 ? 96 : 48;
        return TimeSpan.FromMilliseconds(
            Math.Max(baseDelay.TotalMilliseconds, floor));
    }

    internal static int CountConsecutiveViewportJumpsForSmoke(
        int previousCount,
        TimeSpan sincePreviousJump) =>
        previousCount > 0
        && sincePreviousJump >= TimeSpan.Zero
        && sincePreviousJump < TimeSpan.FromMilliseconds(250)
            ? Math.Min(2, previousCount + 1)
            : 1;

    private void ScheduleLookahead(long rowIndex, int columns)
    {
        // Coalesce row attachment with offset-driven scheduling BEFORE
        // cancelling the old task. The same edge and direction need only
        // one outstanding (or completed) speculative work item.
        var visibleEdge = _lookaheadDirection < 0
            ? GetFirstVisibleRowIndex()
            : GetLastVisibleRowIndex();
        var offset = _galleryScrollViewer?.Offset.Y ?? double.NaN;
        var offsetChange =
            double.IsFinite(offset)
            && double.IsFinite(_lastLookaheadScheduledOffsetY)
                ? Math.Abs(offset - _lastLookaheadScheduledOffsetY)
                : 0;
        var viewportHeight =
            _galleryScrollViewer?.Viewport.Height ?? 0;
        var isLargeJump = IsFullViewportJumpForSmoke(
            offsetChange, viewportHeight);
        if (isLargeJump)
        {
            var now = Stopwatch.GetTimestamp();
            var sincePreviousJump = _lastFullViewportJumpTimestamp > 0
                ? Stopwatch.GetElapsedTime(
                    _lastFullViewportJumpTimestamp, now)
                : TimeSpan.MaxValue;
            _consecutiveFullViewportJumpCount =
                CountConsecutiveViewportJumpsForSmoke(
                    _consecutiveFullViewportJumpCount,
                    sincePreviousJump);
            _lastFullViewportJumpTimestamp = now;
        }

        var delay = LookaheadDelayForScrollForSmoke(
            _session.Options.PrefetchDelay,
            offsetChange,
            viewportHeight,
            _consecutiveFullViewportJumpCount);
        // A ScrollToAsset jump can attach a new row before ScrollViewer
        // changes its Offset, so the geometry-based large-jump branch
        // above may incorrectly see zero. Honour explicit far-seek
        // admission as well, but only while the seek is recent.
        if (_lastFarProgrammaticSeekTimestamp > 0
            && Stopwatch.GetElapsedTime(
                _lastFarProgrammaticSeekTimestamp)
                < TimeSpan.FromMilliseconds(250))
        {
            delay = ProgrammaticSeekLookaheadDelayForSmoke(
                delay, _consecutiveFarProgrammaticSeeks);
        }

        // Whether geometry belongs to the previous viewport must not
        // depend on the configured delay. If the caller already uses a
        // >=48ms delay, a bulk jump still invalidates same-edge reuse.
        // A large seek can be reported while the old viewport geometry
        // is still attached. Do not reuse that old same-edge task just
        // because virtualization has not measured the new rows yet.
        if (!isLargeJump
            && ShouldReuseScheduledLookaheadForSmoke(
                _lookaheadTask is not null,
                visibleEdge,
                _lookaheadDirection,
                _lastLookaheadOffsetEdge,
                _lastLookaheadOffsetDirection))
        {
            return;
        }

        _lastLookaheadScheduledOffsetY = offset;
        _lookaheadScheduleCount++;
        if (visibleEdge >= 0)
        {
            _lastLookaheadOffsetEdge = visibleEdge;
            _lastLookaheadOffsetDirection = _lookaheadDirection;
        }

        // Rows may attach rapidly while the user scrolls. Never enqueue
        // two independent before/after ranges for each attached row:
        // 100k/10k fast-scroll workloads otherwise amplify background
        // thumbnail requests and exceed the product's work budget.
        CancelLookahead();
        if (_session.Options.PrefetchRows <= 0)
        {
            return;
        }

        // Attached rows can be raised before the virtualization layout
        // converges. Resolve visible geometry after the coalescing delay,
        // rather than capturing a stale partial viewport here.
        var session = _session;
        var farSeekTargetIndex = Volatile.Read(ref _pendingFarProgrammaticTargetIndex);
        Interlocked.Exchange(ref _lookaheadLastRow, rowIndex);
        Volatile.Write(
            ref _lookaheadLastScheduledDirection,
            _lookaheadDirection);
        _lookaheadCancellation = new CancellationTokenSource();
        // A speculative offscreen request must not monopolize all native
        // thumbnail workers indefinitely after scrolling stops (#788).
        // Cancel only this lookahead's waiters after a bounded 5s; visible
        // foreground requests own independent tokens and remain unaffected.
        // This is shorter than the unchanged 10s idle acceptance gate.
        _lookaheadCancellation.CancelAfter(TimeSpan.FromSeconds(5));
        _lookaheadScheduledAt = Stopwatch.GetTimestamp();
        _lookaheadScheduledDelay = delay;
        _lookaheadTask = PrefetchViewportLookaheadAsync(
            session,
            rowIndex,
            columns,
            _lookaheadDirection,
            delay,
            farSeekTargetIndex,
            reconcileCoveredEdge: !isLargeJump
                && farSeekTargetIndex < 0
                && delay <= session.Options.PrefetchDelay,
            observationEpoch: session.ObservationEpoch,
            cancellationToken: _lookaheadCancellation.Token);
        TrackTileLoad(_lookaheadTask);
    }

    private async Task PrefetchViewportLookaheadAsync(
        ViewerSession session,
        long attachedRow,
        int columns,
        int direction,
        TimeSpan delay,
        long farSeekTargetIndex,
        bool reconcileCoveredEdge,
        long? observationEpoch,
        CancellationToken cancellationToken)
    {
        try
        {
            // Ordinary wheel scrolling uses the original short delay;
            // a >viewport seek gets up to a 48ms quiet period to avoid
            // speculative source requests for abandoned viewports.
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(
                    delay,
                    cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            // A far programmatic seek must land its requested foreground
            // tile before speculative offscreen source work can occupy all
            // four non-preemptible libvips workers (#536). Ordinary wheel
            // movement, initial attach and nearby seeks never enter this
            // gate, retaining immediate neighboring-row warmup (#634).
            // The lookahead's existing five-second CTS bounds the wait;
            // a real wheel event/new seek clears the pending target.
            if (farSeekTargetIndex >= 0)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var shouldWait =
                        await Dispatcher.UIThread.InvokeAsync(
                            () => Volatile.Read(ref _pendingFarProgrammaticTargetIndex)
                                    == farSeekTargetIndex
                                && !IsAssetReady(farSeekTargetIndex));
                    if (!shouldWait)
                    {
                        break;
                    }

                    await Task.Delay(
                        TimeSpan.FromMilliseconds(16),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            // Snapshot once, after the initial view has had a chance to
            // finish layout. This dispatcher hop must not be bypassed:
            // _rows.GetRealizedContainers and TranslatePoint are UI-only.
            var (beforeRow, afterRow, viewportRows) =
                await Dispatcher.UIThread.InvokeAsync(
                    () =>
                    {
                        var first = GetFirstVisibleRowIndex();
                        var last = GetLastVisibleRowIndex();
                        // Row attachments can schedule against a partially
                        // realized viewport. This task will load the *resolved*
                        // geometry, so record the covered edge rather than
                        // repeatedly cancelling against the old attachment.
                        // Only the current ordinary lookahead may publish it.
                        var coveredEdge = ResolveCoveredLookaheadEdgeForSmoke(
                            first, last, direction, reconcileCoveredEdge,
                            ReferenceEquals(_session, session)
                                && _columns == columns
                                && _lookaheadDirection == direction
                                && !cancellationToken.IsCancellationRequested
                                && _lookaheadCancellation?.Token == cancellationToken
                                && session.IsObservationCurrent(observationEpoch));
                        if (coveredEdge is { } edge)
                        {
                            _lastLookaheadOffsetEdge = edge;
                            _lastLookaheadOffsetDirection = direction;
                        }

                        var outside = ResolveOffscreenLookaheadRowsForSmoke(
                            attachedRow, first, last);
                        return (
                            outside.BeforeRow,
                            outside.AfterRow,
                            first >= 0 && last >= first
                                ? last - first + 1
                                : 1);
                    });
            cancellationToken.ThrowIfCancellationRequested();

            // A small wheel step should look ahead through the next
            // plausible viewport, not stop after two rows. A rapid
            // far seek still gets the old bounded range so obsolete
            // viewports cannot flood source work.
            var plan = ResolveDirectionalLookaheadForSmoke(
                _layoutMode == ViewerLayoutMode.List,
                session.Options.PrefetchRows,
                viewportRows,
                columns,
                session.Diagnostics.AttachedTiles,
                session.Options,
                isFarSeek: delay > session.Options.PrefetchDelay);
            var beforeRows = direction < 0
                ? plan.PreferredSourceRows
                : plan.OppositeSourceRows;
            var afterRows = direction < 0
                ? plan.OppositeSourceRows
                : plan.PreferredSourceRows;
            var afterStartIndex = checked(afterRow * columns);
            var afterCount = afterStartIndex < session.Count
                ? checked((int)Math.Min(
                    session.Count - afterStartIndex,
                    (long)afterRows * columns))
                : 0;
            var beforeStartRow = Math.Max(0, beforeRow - beforeRows + 1);
            var beforeStartIndex = checked(beforeStartRow * columns);
            var beforeCount = beforeRow >= 0 && beforeRows > 0
                ? checked((int)((beforeRow - beforeStartRow + 1) * columns))
                : 0;

            // Request the immediate offscreen row on each side before
            // fetching more distant rows. With PrefetchRows > 1, awaiting
            // far-away source work used to delay actual Bitmap predecode.
            // This split makes NO additional source requests and keeps
            // the existing directional priority and cancellation token.
            var beforeRanges = SplitLookaheadRangeForSmoke(
                beforeStartIndex, beforeCount, columns,
                beforeViewport: true);
            var afterRanges = SplitLookaheadRangeForSmoke(
                afterStartIndex, afterCount, columns,
                beforeViewport: false);
            // Start the existing nearest source requests immediately,
            // but never WAIT for the whole row before bitmap warmup.
            // One unusually slow file must not hold every other decoded
            // presentation hostage. Both tasks are observed and drained
            // on cancellation; source request count/priority is unchanged.
            var nearSourceTasks = new List<Task>(2);
            var nearSources = ResolvePreferredNearSourceFirstForSmoke(
                direction,
                beforeRanges.NearStart, beforeRanges.NearCount,
                afterRanges.NearStart, afterRanges.NearCount);
            // First admitted source requests take the two bounded
            // background permits. Put the intended next row FIRST,
            // including reverse-wheel intent, not always row-before.
            if (nearSources.PreferredCount > 0)
            {
                var preferredSources = session.PrefetchAsync(
                    nearSources.PreferredStart,
                    nearSources.PreferredCount,
                    cancellationToken);
                TrackTileLoad(preferredSources);
                nearSourceTasks.Add(preferredSources);
            }

            if (nearSources.OppositeCount > 0)
            {
                var oppositeSources = session.PrefetchAsync(
                    nearSources.OppositeStart,
                    nearSources.OppositeCount,
                    cancellationToken);
                TrackTileLoad(oppositeSources);
                nearSourceTasks.Add(oppositeSources);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // ScrollIntoView can jump upward from a far-away position.
            // Its last offset direction is NOT the user's next scroll
            // intent. Prefetch sources on both sides above, then decode
            // the preferred next row first and, only with ample pinned
            // viewport capacity, the opposite adjacent row as well.
            // Never let speculative decoding compete with foreground.
            // A full row can contain more than eight columns at
            // desktop width. Partial-row speculative decode still
            // leaves a visible cold strip on an otherwise warm row.
            // The shared planner admits only entire rows whose
            // worst-case native bitmaps fit the configured budget.
            var nextRowCount = columns;
            var totalRows = session.Count / columns
                + (session.Count % columns == 0 ? 0 : 1);
            var (preferredRow, oppositeRow, heading) =
                ResolveBitmapLookaheadHeadingForSmoke(
                    beforeRow, afterRow, totalRows, direction);

            var warmStartIndex = checked(preferredRow * columns);
            var admittedInitialBitmapPlan = false;
            if (nextRowCount > 0
                && warmStartIndex >= 0
                && warmStartIndex < session.Count)
            {
                for (var attempt = 0; attempt < 80; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var state = session.Diagnostics;
                    if (CanWarmAheadOfViewportForSmoke(
                            state.AttachedTiles,
                            state.ReadyTiles,
                            state.ActiveBitmapDecodes))
                    {
                        admittedInitialBitmapPlan = true;
                        _coldDisplayProbe?.RecordPlan(warmStartIndex, "InitialBitmapPlanAdmitted",
                            state.AttachedTiles, state.ReadyTiles, state.ActiveBitmapDecodes);
                        Interlocked.Increment(
                            ref _lookaheadPredecodeEligible);
                        Interlocked.Exchange(
                            ref _lookaheadLastPredecodeStartIndex,
                            warmStartIndex);
                        // Ahead-of-scroll presentations, not merely
                        // encoded files: reserve existing cache capacity
                        // for all attached tiles, then warm successive
                        // preferred rows. Retain nearby reverse rows for
                        // quick direction changes; never raise native
                        // decode concurrency or cache limits.
                        // A clamped outward gesture falls back to the
                        // opposite *source* range. Do not reuse the much
                        // larger forward bitmap horizon on that side.
                        var boundaryFallback = heading != direction;
                        var warmPreferred = boundaryFallback
                            ? Math.Min(plan.PreferredBitmapRows, plan.OppositeSourceRows)
                            : plan.PreferredBitmapRows;
                        var warmOpposite = boundaryFallback
                            ? 0
                            : plan.OppositeBitmapRows;
                        var rowCount = Math.Max(
                            warmPreferred, warmOpposite);
                        for (var ordinal = 0; ordinal < rowCount; ordinal++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (ordinal > 0)
                            {
                                // A full memory-led horizon is admitted
                                // nearest-first, but LRU eviction then
                                // considers the NEXT viewport oldest.
                                // Refresh only still-resident near rows
                                // before far work; never request/decode a
                                // bitmap to repair speculative cache loss.
                                await Dispatcher.UIThread.InvokeAsync(
                                    () => PromoteNearestWarmRows(
                                        session, preferredRow,
                                        oppositeRow, columns,
                                        cancellationToken));
                            }

                            var primaryRow = ResolveBitmapLookaheadRowForSmoke(
                                preferredRow, ordinal, heading, totalRows);
                            var reverseRow = ResolveBitmapLookaheadRowForSmoke(
                                oppositeRow, ordinal, -heading, totalRows);
                            var primaryStart = primaryRow >= 0
                                ? checked(primaryRow * columns)
                                : -1;
                            var reverseStart =
                                oppositeRow >= 0 && reverseRow >= 0
                                    ? checked(reverseRow * columns)
                                    : -1;

                            // Prepare the *entire* next row before
                            // spending the same two source/Bitmap slots on
                            // the reverse neighbor. A simultaneous
                            // Task.WhenAll let a reverse PNG defer the
                            // next forward wheel row, despite enough
                            // eventual offscreen cache capacity.
                            if (ordinal < warmPreferred
                                && primaryStart >= 0
                                && primaryStart < session.Count)
                            {
                                await PredecodeNextRowAsync(
                                    session,
                                    primaryStart,
                                    checked((int)Math.Min(
                                        session.Count - primaryStart,
                                        nextRowCount)),
                                    cancellationToken).ConfigureAwait(false);
                            }

                            if (ordinal < warmOpposite
                                && reverseStart >= 0
                                && reverseStart < session.Count)
                            {
                                await PredecodeNextRowAsync(
                                    session,
                                    reverseStart,
                                    checked((int)Math.Min(
                                        session.Count - reverseStart,
                                        nextRowCount)),
                                    cancellationToken).ConfigureAwait(false);
                            }
                        }

                        // Ensure a full idle lookahead leaves the likely
                        // next row most recent, not the farthest warmed
                        // row. This changes LRU recency only; it never
                        // increases cache entries or native allocations.
                        await Dispatcher.UIThread.InvokeAsync(
                            () => PromoteNearestWarmRows(
                                session, preferredRow,
                                oppositeRow, columns,
                                cancellationToken));

                        break;
                    }

                    await Task.Delay(
                        TimeSpan.FromMilliseconds(25),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            if (!admittedInitialBitmapPlan && warmStartIndex >= 0 && warmStartIndex < session.Count)
            {
                Interlocked.Exchange(ref _lateLookaheadAdmissionMissTarget, warmStartIndex);
                if (_coldDisplayProbe is { } probe)
                {
                    var miss = session.Diagnostics;
                    probe.RecordPlan(warmStartIndex, "InitialBitmapPlanMissed",
                        miss.AttachedTiles, miss.ReadyTiles, miss.ActiveBitmapDecodes);
                }
            }

            // The near requests were started before Bitmap warmup; join
            // them now so any source error is still reported, without
            // imposing an all-tiles-ready barrier on visible-ahead Bitmaps.
            await Task.WhenAll(nearSourceTasks).ConfigureAwait(false);

            // #805: if the initial bitmap admission window was missed,
            // allow the immediate adjacent row one bounded readiness
            // recheck before distant cold sources consume the original
            // five-second viewport CTS. Keep the original foreground
            // predicate, worker/cache bounds and cancellation semantics.
            var attemptedEarlyNearest = false;
            if (!admittedInitialBitmapPlan
                && session.Options.PrefetchRows >= 2
                && plan.PreferredBitmapRows > 0
                && heading == direction
                && warmStartIndex >= 0
                && warmStartIndex < session.Count)
            {
                for (var attempt = 0; attempt < 12; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var state = session.Diagnostics;
                    if (CanWarmAheadOfViewportForSmoke(
                            state.AttachedTiles, state.ReadyTiles,
                            state.ActiveBitmapDecodes))
                    {
                        attemptedEarlyNearest = true;
                        _coldDisplayProbe?.RecordPlan(warmStartIndex, "EarlyNearestAdmitted",
                            state.AttachedTiles, state.ReadyTiles, state.ActiveBitmapDecodes);
                        Interlocked.Increment(ref _earlyNearestRowsAttempted);
                        Interlocked.Increment(ref _lookaheadPredecodeEligible);
                        Interlocked.Exchange(ref _lookaheadLastPredecodeStartIndex, warmStartIndex);
                        await PredecodeNextRowAsync(
                            session, warmStartIndex,
                            checked((int)Math.Min(session.Count - warmStartIndex, nextRowCount)),
                            cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(25),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            // Longer-range source prefetch still runs, but only after the
            // near rows have had an opportunity to become decoded Bitmaps.
            // Keep both directions bounded by the original PrefetchRows.
            cancellationToken.ThrowIfCancellationRequested();
            if (direction < 0 && beforeRanges.FarCount > 0)
            {
                await session.PrefetchAsync(
                    beforeRanges.FarStart,
                    beforeRanges.FarCount,
                    cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (afterRanges.FarCount > 0)
            {
                await session.PrefetchAsync(
                    afterRanges.FarStart,
                    afterRanges.FarCount,
                    cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (direction >= 0 && beforeRanges.FarCount > 0)
            {
                await session.PrefetchAsync(
                    beforeRanges.FarStart,
                    beforeRanges.FarCount,
                    cancellationToken).ConfigureAwait(false);
            }

            Interlocked.Increment(ref _lookaheadSourcesComplete);

            // #805: continue warming nearby decoded presentations while
            // the user is idle, not just for one two-viewport slice.
            // The original coalesced lookahead token (5s maximum) and
            // cancellation on viewport changes still own this work.
            // Far-seek lookahead reaches here only *after* its target has
            // become ready, so the newly visible position wins priority.
            // A real outward gesture clamped at either library edge
            // may use the bounded inward neighbour plan above. It is not
            // inward navigation: do not turn that fallback into a
            // progressive walk through distant, unrequested originals.
            if (session.Options.PrefetchRows >= 2
                && plan.PreferredBitmapRows > 0
                && heading == direction)
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(300),
                    cancellationToken).ConfigureAwait(false);
                // An initial readiness miss must not skip unprepared
                // adjacent rows. The bounded early attempt accounts for
                // just the first row; the original cursor otherwise applies.
                var nextIdleOffset = !admittedInitialBitmapPlan
                    ? (attemptedEarlyNearest ? 1 : 0)
                    : plan.PreferredBitmapRows;

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var state = session.Diagnostics;
                    var rowsWithHeadroom = ResolveIdleProgressiveRowsForSmoke(
                        viewportRows, columns, session.Options, state);
                    if (rowsWithHeadroom == 0
                        || !CanWarmAheadOfViewportForSmoke(
                            state.AttachedTiles, state.ReadyTiles,
                            state.ActiveBitmapDecodes))
                    {
                        break;
                    }

                    // Advance in two-row batches, never in one giant
                    // uninterruptible request. Recheck the actual decoded
                    // cache and foreground decoder between every row.
                    var preparedThisBatch = 0;
                    var batchRows = Math.Min(2, rowsWithHeadroom);
                    for (var batchRow = 0; batchRow < batchRows; batchRow++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = ResolveBitmapLookaheadRowForSmoke(
                            preferredRow, nextIdleOffset, heading, totalRows);
                        if (row < 0)
                        {
                            break;
                        }

                        state = session.Diagnostics;
                        if (ResolveIdleProgressiveRowsForSmoke(
                                viewportRows, columns,
                                session.Options, state) == 0
                            || !CanWarmAheadOfViewportForSmoke(
                                state.AttachedTiles, state.ReadyTiles,
                                state.ActiveBitmapDecodes))
                        {
                            break;
                        }

                        var index = checked(row * columns);
                        var predecodedBefore = Interlocked.Read(
                            ref _lookaheadBitmapsPredecoded);
                        await PredecodeNextRowAsync(
                            session, index,
                            checked((int)Math.Min(
                                session.Count - index, columns)),
                            cancellationToken).ConfigureAwait(false);
                        nextIdleOffset++;
                        preparedThisBatch++;
                        if (Interlocked.Read(
                                ref _lookaheadBitmapsPredecoded)
                            > predecodedBefore)
                        {
                            Interlocked.Increment(
                                ref _idleProgressiveRowsPrepared);
                        }
                    }

                    if (preparedThisBatch == 0)
                    {
                        break;
                    }

                    // Keep imminent tiles recent throughout a long idle
                    // pass; protect capacity for the next user gesture.
                    await Dispatcher.UIThread.InvokeAsync(
                        () => PromoteNearestWarmRows(
                            session, preferredRow, oppositeRow,
                            columns, cancellationToken));
                    // A real pointer/seek can supersede the task here.
                    // No work remains active beyond the original CTS.
                    await Task.Delay(
                        TimeSpan.FromMilliseconds(25),
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    // One slow or unavailable visible thumbnail must not disable
    // lookahead for an otherwise ready, small Grid/List viewport.
    // Previous attachedTiles / 8 became ZERO for 4-7 tiles, making
    // even a single failed tile block all decoded next-row warmup.
    // Keep foreground-first behavior: never predecode while a visible
    // bitmap decoder is active or before a tiny viewport is fully ready.
    internal static bool CanWarmAheadOfViewportForSmoke(
        int attachedTiles,
        int readyTiles,
        int activeBitmapDecodes)
    {
        if (attachedTiles <= 0
            || activeBitmapDecodes != 0
            || readyTiles < 0
            || readyTiles > attachedTiles)
        {
            return false;
        }

        // Keep 1-3 tile windows fully ready before warming: at that
        // size a single tile may be most of the actual viewport.
        // Larger windows tolerate one delayed tile, never more than
        // two, and never expand cache, native decode or row budgets.
        var toleratedSlowTiles = attachedTiles >= 4
            ? Math.Min(2, Math.Max(1, attachedTiles / 8))
            : 0;
        return readyTiles >= attachedTiles - toleratedSlowTiles;
    }

    // #805: idle time may fill *spare* decoded-cache capacity, but it
    // must not evict already-visible or near-future presentations. The
    // background task also has the existing five-second cancellation cap.
    // Unlike MetadataPageSize, this is a memory safety budget, not a
    // user-visible pagination limit.
    internal static int ResolveIdleProgressiveRowsForSmoke(
        int visibleRows,
        int columns,
        ViewerOptions options,
        ViewerRuntimeDiagnostics state)
    {
        if (visibleRows <= 0
            || columns <= 0
            || options.DecodedThumbnailMaxDimension is <= 0 or > 32768)
        {
            return 0;
        }

        var dimension = (long)options.DecodedThumbnailMaxDimension;
        var worstCaseBytes = dimension * dimension * 4L;
        var freeEntries = Math.Max(
            0L,
            (long)options.DecodedBitmapEntryLimit
                - state.DecodedBitmapEntries);
        var freeBytes = Math.Max(
            0L,
            options.DecodedBitmapByteLimit
                - state.DecodedBitmapBytes);
        var freeSlots = Math.Min(
            freeEntries,
            freeBytes / worstCaseBytes);
        // Reserve another viewport for a new gesture. Stop instead of
        // entering LRU eviction with speculative work.
        var safetyReserve = Math.Max(
            (long)state.AttachedTiles,
            (long)visibleRows * columns);
        var safeRows = Math.Max(0L, freeSlots - safetyReserve) / columns;
        return (int)Math.Min(
            safeRows,
            Math.Min(2L * visibleRows, 96L));
    }

    // Use the configured decoded Bitmap cache as the normal-scroll
    // lookahead budget, not an independent arbitrary row ceiling. A
    // source row is useful only if its presentation can be prepared.
    // Reserve resident space for all attached tiles and the immediate
    // reverse neighborhood; spend remaining capacity forward. Cache
    // admission and the foreground-aware scheduler remain authoritative.
    //
    // A rapid programmatic seek is different: intermediate viewports
    // must never exhaust source work while a user is still jumping.
    // Keep the proven 2-Grid / 3-List near-seek handoff and allow
    // ordinary pointer-wheel browsing to return to the budget plan.
    internal static (int PreferredSourceRows, int OppositeSourceRows,
        int PreferredBitmapRows, int OppositeBitmapRows)
        ResolveDirectionalLookaheadForSmoke(
            bool isList,
            int configuredRows,
            int visibleRows,
            int columns,
            int attachedTiles,
            ViewerOptions options,
            bool isFarSeek)
    {
        if (configuredRows <= 0
            || visibleRows <= 0
            || columns <= 0
            || attachedTiles < 0)
        {
            return (0, 0, 0, 0);
        }

        // Opt-in PrefetchRows=1 deliberately keeps the original
        // low-work behavior; >=2 enables the memory-led product policy.
        var adaptive = configuredRows >= 2 && !isFarSeek;
        var minimumForward = adaptive
            ? (int)Math.Min(
                int.MaxValue,
                Math.Max(
                    (long)configuredRows,
                    (long)visibleRows + (isList ? 3L : 1L)))
            : isFarSeek
                ? isList && configuredRows >= 2
                    ? 3
                    : Math.Min(2, configuredRows)
                : configuredRows;
        var oppositeSourceRows = adaptive
            ? Math.Min(configuredRows, isList ? 3 : 2)
            : minimumForward;

        // Use worst-case *decoded* RGBA bytes per tile. Encoded source
        // cache bytes are not interchangeable with this native budget.
        // Invalid/unknown geometry never authorizes Bitmap admission.
        var dimension = (long)options.DecodedThumbnailMaxDimension;
        if (dimension is <= 0 or > 32768)
        {
            return (minimumForward, oppositeSourceRows, 0, 0);
        }

        var bytesPerTile = dimension * dimension * 4L;
        var capacityEntries = Math.Min(
            (long)options.DecodedBitmapEntryLimit,
            options.DecodedBitmapByteLimit / bytesPerTile);
        var availableEntries =
            Math.Max(0L, capacityEntries - attachedTiles);
        var availableRows = (int)Math.Min(
            int.MaxValue, availableEntries / columns);
        if (availableRows <= 0)
        {
            return (minimumForward, oppositeSourceRows, 0, 0);
        }

        // Reverse memory is kept small but nonzero when possible so
        // reversing one wheel tick does not expose another cold edge.
        // Keep the old far-seek near-row count exactly as validated by
        // Grid/List strict first-raster CI.
        // A larger cache is a *retention* budget, not permission to
        // predecode thousands of cold files on initial window attach.
        // Keep normal lookahead within three viewports per scheduling
        // pass; previously displayed rows remain in the larger LRU and
        // are reused as scrolling advances. Far-seek bounds stay intact.
        if (adaptive)
        {
            availableRows = Math.Min(
                availableRows,
                (int)Math.Min(96L, 3L * visibleRows));
        }

        var reverseGoal = Math.Min(
            oppositeSourceRows, isList ? 2 : 1);
        var reverseRows = availableRows >= 2
            ? Math.Min(
                reverseGoal,
                Math.Max(1, availableRows / 4))
            : 0;
        var forwardRows = availableRows - reverseRows;
        if (!adaptive)
        {
            forwardRows = Math.Min(forwardRows, minimumForward);
        }

        // On normal scrolling, the forward source horizon must cover
        // every row we intend to predecode. Neither the old 8/18
        // source limits nor the old 6/14 Bitmap limits apply.
        var forwardSourceRows = adaptive
            ? Math.Max(minimumForward, forwardRows)
            : minimumForward;
        return (
            forwardSourceRows,
            oppositeSourceRows,
            forwardRows,
            reverseRows);
    }

    // Extend only List's configured 2+ source lookahead by one row
    // when the visible viewport + three rows on EACH side fit the
    // existing native bitmap entry/byte budget. Small List/disabled
    // settings and all Grid layouts preserve exactly their old range.
    internal static int ResolveListLookaheadRowsForSmoke(
        bool isList,
        int configuredRows,
        ViewerOptions options,
        int attachedTiles) =>
        isList
        && configuredRows >= 2
        && HasSecondaryWarmCapacityForSmoke(
            options, attachedTiles, nextRowCount: 3)
            ? Math.Max(3, configuredRows)
            : configuredRows;

    internal static long ResolveAdditionalListWarmRowForSmoke(
        bool isList,
        int lookaheadRows,
        long nearRow,
        int direction,
        long assetCount,
        int ordinal)
    {
        if (!isList
            || ordinal < 2
            || lookaheadRows < ordinal
            || nearRow < 0
            || nearRow >= assetCount
            || direction is not (1 or -1))
        {
            return -1;
        }

        var target = nearRow + (long)(ordinal - 1) * direction;
        return target >= 0 && target < assetCount ? target : -1;
    }

    // Return the next (not the first) offscreen List row, preserving
    // nearest-first warm order. Grid warms full seven-column rows as
    // before. This never requests an item beyond PrefetchRows or Count.
    internal static long ResolveSecondListWarmRowForSmoke(
        bool isList,
        int prefetchRows,
        long nearRow,
        int direction,
        long assetCount)
    {
        if (!isList
            || prefetchRows < 2
            || nearRow < 0
            || nearRow >= assetCount
            || direction is not (1 or -1))
        {
            return -1;
        }

        var second = nearRow + direction;
        return second >= 0 && second < assetCount ? second : -1;
    }

    internal static bool HasSecondaryWarmCapacityForSmoke(
        ViewerOptions options,
        int attachedTiles,
        int nextRowCount)
    {
        // Avoid checked arithmetic overflow for invalid/excessive caller
        // dimensions; no speculative decode when the budget is unknown.
        if (options.DecodedThumbnailMaxDimension is <= 0 or > 32768
            || attachedTiles < 0
            || nextRowCount <= 0)
        {
            return false;
        }

        var combinedEntries = (long)attachedTiles
            + 2L * nextRowCount;
        var dimension = (long)options.DecodedThumbnailMaxDimension;
        var worstCaseBytesPerEntry = dimension * dimension * 4L;
        return combinedEntries <= options.DecodedBitmapEntryLimit
            && combinedEntries <= options.DecodedBitmapByteLimit
                / worstCaseBytesPerEntry;
    }

    // Keep the *next* real viewport's decoded presentations ahead of
    // more distant speculative rows in the bounded cache's LRU ordering.
    // Missing/evicted residents stay missing: do not create I/O or decode
    // work on this path, and do not hold extra leases across awaits.
    internal static bool PromoteResidentWarmThumbnailForSmoke(
        DecodedBitmapCache cache,
        ViewerThumbnail thumbnail)
    {
        if (!cache.TryAcquireExisting(thumbnail, out var lease)
            || lease is null)
        {
            return false;
        }

        lease.Dispose();
        return true;
    }

    private void PromoteNearestWarmRows(
        ViewerSession session,
        long preferredRow,
        long oppositeRow,
        int columns,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_session, session))
        {
            return;
        }

        // Touch the reverse neighbor first, then the preferred edge,
        // so the intended scroll direction remains most recent.
        PromoteResidentWarmRow(session, oppositeRow, columns);
        if (preferredRow != oppositeRow)
        {
            PromoteResidentWarmRow(session, preferredRow, columns);
        }
    }

    private void PromoteResidentWarmRow(
        ViewerSession session,
        long row,
        int columns)
    {
        if (row < 0 || columns <= 0)
        {
            return;
        }

        var start = checked(row * (long)columns);
        if (start >= session.Count)
        {
            return;
        }

        var end = Math.Min(session.Count, start + columns);
        for (var index = start; index < end; index++)
        {
            if (_warmPresentations.TryGetValue(
                    index, out var warm)
                && session.IsObservationCurrent(warm.SessionObservationEpoch))
            {
                if (session.BitmapCache.TryAcquireExistingByCacheIdentity(
                        warm.CacheIdentity, out var lease)
                    && lease is not null)
                {
                    lease.Dispose();
                }
            }
        }
    }

    // A slow metadata/source request in one slot must not serialize the
    // entire next row. Two bounded workers overlap I/O only; the shared
    // DecodedBitmapCache.DecodeGate still caps native bitmap decoding,
    // and the existing entry/byte budget remains the admission limit.
    private async Task PredecodeNextRowAsync(
        ViewerSession session,
        long startIndex,
        int count,
        CancellationToken cancellationToken)
    {
        var nextOffset = -1;

        async Task WorkerAsync()
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var offset = Interlocked.Increment(ref nextOffset);
                if (offset >= count)
                {
                    return;
                }

                await PredecodeOneTileAsync(
                    session,
                    startIndex + offset,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        if (count <= 0)
        {
            return;
        }

        if (count == 1)
        {
            await WorkerAsync().ConfigureAwait(false);
            return;
        }

        await Task.WhenAll(WorkerAsync(), WorkerAsync())
            .ConfigureAwait(false);
    }

    private async Task PredecodeOneTileAsync(
        ViewerSession session,
        long index,
        CancellationToken cancellationToken)
    {
        DecodedBitmapLease? lease = null;
        var probe = _coldDisplayProbe;
        var attempt = probe?.Begin(index, "PredecodeStart") ?? 0;
        try
        {
            var asset = await session.GetAssetAsync(
                index, cancellationToken).ConfigureAwait(false);
            probe?.Record(index, attempt, "PredecodeMetadata", asset.Id, asset.SourceRevision);
            var thumbnail = await session.GetThumbnailAsync(
                asset,
                ViewerThumbnailPriority.Background,
                cancellationToken).ConfigureAwait(false);
            probe?.Record(index, attempt, "PredecodeSource", asset.Id, asset.SourceRevision);
            if (!session.IsObservationCurrent(thumbnail.SessionObservationEpoch)) return;
            lease = await session.BitmapCache.AcquireAsync(
                thumbnail,
                cancellationToken).ConfigureAwait(false);
            probe?.Record(index, attempt, "PredecodeLease", asset.Id, asset.SourceRevision);

            // A decoded resident and its lightweight descriptor must
            // become available together on the UI dispatcher.
            var acquired = lease;
            await Dispatcher.UIThread.InvokeAsync(
                () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (ReferenceEquals(_session, session)
                        && session.IsObservationCurrent(thumbnail.SessionObservationEpoch))
                    {
                        RememberWarmPresentation(
                            index,
                            asset,
                            thumbnail);
                        if (probe is not null && _warmPresentations.TryGetValue(index, out var warm)
                            && SameSource(warm.Asset, asset))
                            probe.Record(index, attempt, "PredecodeDescriptor", asset.Id, asset.SourceRevision);
                        Interlocked.Increment(
                            ref _lookaheadBitmapsPredecoded);
                    }

                    acquired.Dispose();
                });
            lease = null;
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            probe?.Record(index, attempt, "PredecodeCancelled");
        }
        catch (ObjectDisposedException)
            when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // A failed/offline background tile must not abort unrelated
            // warm workers or mark foreground tiles as failed.
            Trace.TraceWarning(
                "Viewer lookahead bitmap preparation failed: {0}",
                exception);
        }
        finally
        {
            if (lease is not null)
            {
                var orphan = lease;
                await Dispatcher.UIThread.InvokeAsync(
                    orphan.Dispose);
            }
        }
    }

    private sealed class ViewerRowControl : StackPanel
    {
        private readonly long _rowIndex;
        private readonly int _columns;
        private readonly ThumbnailViewerControl _owner;

        public ViewerRowControl(
            ThumbnailViewerControl owner,
            ViewerSession session,
            long rowIndex,
            int columns,
            ViewerLayoutMode layoutMode,
            double tileWidth,
            double tileHeight)
        {
            _owner = owner;
            _rowIndex = rowIndex;
            _columns = columns;

            Orientation = Orientation.Horizontal;
            Spacing = session.Options.TileSpacing;
            Height =
                layoutMode == ViewerLayoutMode.Grid
                    ? tileHeight + session.Options.TileSpacing
                    : tileHeight;

            var start = checked(rowIndex * columns);
            for (var column = 0; column < columns; column++)
            {
                var index = start + column;
                if (index >= session.Count)
                {
                    break;
                }

                Children.Add(new ViewerTileControl(
                    _owner,
                    session,
                    index,
                    layoutMode,
                    tileWidth,
                    tileHeight));
            }

            AttachedToVisualTree += (_, _) =>
            {
                _owner.EnsureScrollTracking();
                _owner.ScheduleLookahead(_rowIndex, _columns);
            };
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1001:Types that own disposable fields should be disposable",
        Justification = "The tile cancellation source is cancelled and disposed on visual detach.")]
    private sealed class ViewerTileControl : Border
    {
        private readonly ThumbnailViewerControl _owner;
        private readonly ViewerSession _session;
        private readonly long _index;
        private readonly ViewerLayoutMode _layoutMode;
        private readonly Image _image;
        private readonly TextBlock? _label;
        private readonly TextBlock? _listSecondary;
        private readonly TileCaptionOverlay? _captionOverlay;
        private readonly Grid? _gridLayers;
        private readonly Grid? _listPanel;
        private Control? _actionOverlay;
        private Control? _selectionBadge;
        private Border? _failureOverlay;
        private Button? _retryButton;
        private CancellationTokenSource? _loadCancellation;
        private DecodedBitmapLease? _bitmapLease;
        private ViewerAsset? _asset;
        private string? _failureReason;
        private bool _isReady;
        private bool _isLoading;
        private bool _isAttached;
        private long? _pendingObservationEpoch;
        private long? _presentedObservationEpoch;
        private long? _retriedStaleObservationEpoch;
        private long _loadStartedAt;
        private long _coldDisplayAttempt;
        private long _coldDisplayAssignedAttempt;
        private ViewerColdDisplayDrawImage? _coldDisplayDraw;
        public ViewerReadyTileTiming? ReadyTimingForDiagnostics { get; private set; }
        private bool _hovered;
        private bool _pressed;

        private static readonly IBrush TileBackground =
            ViewerVisualTokens.Surface;
        private static readonly IBrush SelectedBorder =
            ViewerVisualTokens.Selection;
        private static readonly IBrush SelectedHoverBorder =
            ViewerVisualTokens.Focus;
        private static readonly IBrush HoverBorder =
            ViewerVisualTokens.BorderStrong;
        private static readonly IBrush PressedBorder =
            ViewerVisualTokens.Focus;
        private static readonly IBrush FocusBorder =
            ViewerVisualTokens.Focus;
        private static readonly IBrush OverlayBackground =
            ViewerVisualTokens.Overlay;
        private static readonly IBrush OverlayBorder =
            ViewerVisualTokens.BorderStrong;
        public ViewerTileControl(
            ThumbnailViewerControl owner,
            ViewerSession session,
            long index,
            ViewerLayoutMode layoutMode,
            double tileWidth,
            double tileHeight)
        {
            _owner = owner;
            _session = session;
            _index = index;
            _layoutMode = layoutMode;

            Width = tileWidth;
            Height = tileHeight;
            Focusable = true;
            Padding = new Thickness(0);
            BorderThickness = new Thickness(2);
            BorderBrush = Brushes.Transparent;
            CornerRadius =
                new CornerRadius(
                    layoutMode == ViewerLayoutMode.Grid
                        ? GridCornerRadius
                        : 7);
            ClipToBounds = true;
            Background = TileBackground;

            _image = new Image
            {
                Stretch =
                    layoutMode == ViewerLayoutMode.Grid
                        ? Stretch.UniformToFill
                        : Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };

            if (layoutMode == ViewerLayoutMode.List)
            {
                _label = new TextBlock
                {
                    Text = " ",
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontSize = ViewerVisualTokens.BodyFontSize,
                    FontWeight = FontWeight.Medium,
                    Foreground = ViewerVisualTokens.Foreground
                };
                _listSecondary = new TextBlock
                {
                    Text = " ",
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontSize = ViewerVisualTokens.CaptionFontSize,
                    Foreground = ViewerVisualTokens.MutedForeground
                };
                _captionOverlay = null;
            }
            else
            {
                _label = null;
                _listSecondary = null;
                _captionOverlay =
                    new TileCaptionOverlay(tileWidth);
            }

            if (layoutMode == ViewerLayoutMode.List)
            {
                _image.Width =
                    Math.Max(48, tileHeight - 10);
                _image.Height =
                    Math.Max(48, tileHeight - 10);
                _image.Margin = new Thickness(4);

                var panel = new Grid
                {
                    ColumnDefinitions =
                        new ColumnDefinitions("Auto,*,Auto"),
                    ColumnSpacing = 10
                };
                _listPanel = panel;
                _gridLayers = null;
                panel.Children.Add(_image);

                var text =
                    new StackPanel
                    {
                        Spacing = 3,
                        VerticalAlignment =
                            VerticalAlignment.Center
                    };
                text.Children.Add(_label!);
                text.Children.Add(_listSecondary!);
                Grid.SetColumn(text, 1);
                panel.Children.Add(text);

                Child = panel;
            }
            else
            {
                var layers = new Grid();
                _gridLayers = layers;
                layers.Children.Add(_image);

                layers.Children.Add(_captionOverlay!);
                Child = layers;
                _listPanel = null;
            }

            PointerPressed += OnPointerPressed;
            PointerReleased += OnPointerReleased;
            PointerEntered += OnPointerEntered;
            PointerExited += OnPointerExited;
            GotFocus += OnFocusChanged;
            LostFocus += OnFocusChanged;
            AttachedToVisualTree += OnAttached;
            DetachedFromVisualTree += OnDetached;
        }

        private const string InfoOverlayIconPath =
            "M12 21a9 9 0 100-18 9 9 0 000 18z M12 10.5v6 M12 7.5h.01";
        private const string ExpandOverlayIconPath =
            "M8.25 3.75h-4.5v4.5 M15.75 3.75h4.5v4.5 M8.25 20.25h-4.5v-4.5 M15.75 20.25h4.5v-4.5";

        private static Button CreateOverlayButton(
            string pathData,
            string tooltip,
            string? acceleratorKey = null)
        {
            var icon =
                new Avalonia.Controls.Shapes.Path
                {
                    Data = Geometry.Parse(pathData),
                    Stroke = ViewerVisualTokens.Foreground,
                    StrokeThickness = 1.8,
                    Stretch = Stretch.Uniform,
                    Width = 15,
                    Height = 15,
                    HorizontalAlignment =
                        HorizontalAlignment.Center,
                    VerticalAlignment =
                        VerticalAlignment.Center
                };

            var button =
                new Button
                {
                    Content = icon,
                    Width = 30,
                    Height = 30,
                    MinWidth = 30,
                    MinHeight = 30,
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(8),
                    Background = OverlayBackground,
                    Foreground = ViewerVisualTokens.Foreground,
                    BorderBrush = OverlayBorder,
                    BorderThickness = new Thickness(1),
                    HorizontalContentAlignment =
                        HorizontalAlignment.Center,
                    VerticalContentAlignment =
                        VerticalAlignment.Center
                };
            button.Resources["ButtonBackgroundPointerOver"] =
                ViewerVisualTokens.Hover;
            button.Resources["ButtonBorderBrushPointerOver"] =
                ViewerVisualTokens.Focus;
            button.Resources["ButtonForegroundPointerOver"] =
                ViewerVisualTokens.Foreground;
            button.Resources["ButtonBackgroundPressed"] =
                ViewerVisualTokens.Pressed;
            button.Resources["ButtonBorderBrushPressed"] =
                ViewerVisualTokens.Focus;
            button.Resources["ButtonForegroundPressed"] =
                ViewerVisualTokens.Foreground;
            ToolTip.SetTip(button, tooltip);
            ViewerVisualTokens.Name(
                button,
                tooltip,
                acceleratorKey: acceleratorKey);
            return button;
        }

        public long Index => _index;

        internal ViewerColdDisplayGeometry ColdDisplayGeometry(Visual root)
        {
            var origin = _image.TranslatePoint(default, root);
            var imageBounds = origin is { } p
                ? new ViewerColdDisplayRect(p.X, p.Y, _image.Bounds.Width, _image.Bounds.Height)
                : (ViewerColdDisplayRect?)null;
            return new ViewerColdDisplayGeometry(Stopwatch.GetTimestamp(), _index, _asset?.Id,
                _asset?.SourceRevision, _coldDisplayAttempt, _coldDisplayAssignedAttempt,
                _isAttached, _isReady, _image.Source is not null,
                IsArrangeValid && _image.IsArrangeValid, _image.IsEffectivelyVisible,
                _coldDisplayDraw is not null && ReferenceEquals(_image.Source, _coldDisplayDraw),
                imageBounds);
        }

        public bool IsReady => _isReady;

        internal bool IsLoadingForDiagnostics => _isLoading;


        public bool IsFailed =>
            _failureOverlay?.IsVisible == true;

        public string? FailureReason =>
            _failureReason;

        public bool IsSelected { get; private set; }

        private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            _isAttached = true;
            _owner.SelectionChanged += OnSelectionChanged;
            UpdateSelection();
            _owner.CompletePendingAssetFocus(this);
            _session.NotifyTileAttached();
            StartLoad();
        }

        private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
        {
            _isAttached = false;
            _owner.SelectionChanged -= OnSelectionChanged;
            _session.NotifyTileDetached();
            CancelLoad();
        }

        private void OnPointerEntered(
            object? sender,
            PointerEventArgs e)
        {
            _hovered = true;
            UpdateVisualState();
        }

        private void OnPointerExited(
            object? sender,
            PointerEventArgs e)
        {
            _hovered = false;
            _pressed = false;
            UpdateVisualState();
        }

        private void OnPointerReleased(
            object? sender,
            PointerReleasedEventArgs e)
        {
            _pressed = false;
            UpdateVisualState();
        }

        private void OnFocusChanged(
            object? sender,
            RoutedEventArgs e) =>
            UpdateVisualState();

        private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            _pressed = true;
            UpdateVisualState();
            if (e.GetCurrentPoint(this).Properties.PointerUpdateKind
                == PointerUpdateKind.RightButtonPressed)
            {
                if (!_owner.IsAssetSelected(_index))
                {
                    _owner.SelectAsset(
                        _index,
                        scrollIntoView: false,
                        ViewerSelectionMode.Replace);
                }

                Focus();

                _owner.AssetContextRequested?.Invoke(
                    _owner,
                    new ViewerAssetContextRequestedEventArgs(
                        _index,
                        this));
                e.Handled = true;
                return;
            }

            if (e.Source is Button
                || (e.Source as Visual)
                    ?.FindAncestorOfType<Button>() is not null)
            {
                return;
            }

            var mode =
                e.KeyModifiers.HasFlag(
                    KeyModifiers.Shift)
                    ? ViewerSelectionMode.Range
                    : e.KeyModifiers.HasFlag(
                        KeyModifiers.Control)
                        ? ViewerSelectionMode.Toggle
                        : ViewerSelectionMode.Replace;

            _owner.SelectAsset(
                _index,
                scrollIntoView: false,
                mode);
            Focus();

            if (e.ClickCount >= 2
                && mode == ViewerSelectionMode.Replace)
            {
                _owner.AssetInvoked?.Invoke(
                    _owner,
                    _index);
            }

            e.Handled = true;
        }

        private void OnSelectionChanged(
            object? sender,
            ViewerSelectionSnapshot selection) =>
            UpdateSelection();

        private void UpdateSelection()
        {
            IsSelected =
                _owner.IsAssetSelected(
                    _index);
            UpdateVisualState();
        }

        private void UpdateVisualState()
        {
            var visualState =
                ResolveTileVisualState(
                    IsSelected,
                    _hovered,
                    _pressed,
                    IsKeyboardFocusWithin);

            BorderBrush =
                visualState switch
                {
                    ViewerTileVisualState.SelectedHover =>
                        SelectedHoverBorder,
                    ViewerTileVisualState.Selected =>
                        SelectedBorder,
                    ViewerTileVisualState.Pressed =>
                        PressedBorder,
                    ViewerTileVisualState.Hover =>
                        HoverBorder,
                    ViewerTileVisualState.Focus =>
                        FocusBorder,
                    _ => Brushes.Transparent
                };

            Background =
                visualState switch
                {
                    ViewerTileVisualState.SelectedHover =>
                        ViewerVisualTokens.SelectedHover,
                    ViewerTileVisualState.Selected =>
                        ViewerVisualTokens.SelectedSurface,
                    ViewerTileVisualState.Pressed =>
                        ViewerVisualTokens.Pressed,
                    ViewerTileVisualState.Hover =>
                        ViewerVisualTokens.Hover,
                    _ => TileBackground
                };

            var showActions =
                ShouldShowTileActions(
                    _layoutMode,
                    IsSelected,
                    _hovered,
                    IsKeyboardFocusWithin);
            if (showActions)
            {
                EnsureActionOverlay();
            }

            if (_actionOverlay is not null)
            {
                _actionOverlay.IsVisible =
                    showActions;
            }

            var showBadge =
                IsSelected
                && _layoutMode == ViewerLayoutMode.Grid;
            if (showBadge)
            {
                EnsureSelectionBadge();
            }

            if (_selectionBadge is not null)
            {
                _selectionBadge.IsVisible =
                    showBadge;
            }
        }

        private void EnsureActionOverlay()
        {
            if (_actionOverlay is not null)
            {
                return;
            }

            var actions =
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    HorizontalAlignment =
                        HorizontalAlignment.Right,
                    VerticalAlignment =
                        _layoutMode == ViewerLayoutMode.Grid
                            ? VerticalAlignment.Top
                            : VerticalAlignment.Center,
                    Margin =
                        _layoutMode == ViewerLayoutMode.Grid
                            ? new Thickness(0, 8, 8, 0)
                            : new Thickness(4)
                };

            var info =
                CreateOverlayButton(
                    InfoOverlayIconPath,
                    "詳細 (I)",
                    "I");
            info.Click +=
                (_, _) =>
                {
                    _owner.SelectAsset(
                        _index,
                        scrollIntoView: false);
                    _owner.AssetDetailRequested?.Invoke(
                        _owner,
                        _index);
                };
            actions.Children.Add(info);

            var open =
                CreateOverlayButton(
                    ExpandOverlayIconPath,
                    "大きく表示",
                    "Enter");
            open.Click +=
                (_, _) =>
                {
                    _owner.SelectAsset(
                        _index,
                        scrollIntoView: false);
                    _owner.AssetInvoked?.Invoke(
                        _owner,
                        _index);
                };
            actions.Children.Add(open);

            _actionOverlay = actions;

            if (_layoutMode == ViewerLayoutMode.Grid)
            {
                _gridLayers!.Children.Add(actions);
            }
            else
            {
                Grid.SetColumn(actions, 2);
                _listPanel!.Children.Add(actions);
            }
        }

        public List<ViewerTileActionGeometry>
            GetActionGeometryForSmoke()
        {
            EnsureActionOverlay();
            _actionOverlay!.IsVisible = true;
            UpdateLayout();

            var result =
                new List<ViewerTileActionGeometry>();
            foreach (var button in _actionOverlay
                         .GetVisualDescendants()
                         .OfType<Button>())
            {
                var buttonOrigin =
                    button.TranslatePoint(
                        new Point(0, 0),
                        this)
                    ?? throw new InvalidOperationException(
                        "Unable to translate overlay button bounds.");
                var buttonRect =
                    new Rect(
                        buttonOrigin,
                        button.Bounds.Size);

                var icon =
                    button.GetVisualDescendants()
                        .OfType<Avalonia.Controls.Shapes.Path>()
                        .FirstOrDefault();
                if (icon is null)
                {
                    continue;
                }

                var iconOrigin =
                    icon.TranslatePoint(
                        new Point(0, 0),
                        this)
                    ?? throw new InvalidOperationException(
                        "Unable to translate overlay icon bounds.");
                result.Add(
                    new ViewerTileActionGeometry(
                        buttonRect,
                        new Rect(
                            iconOrigin,
                            icon.Bounds.Size)));
            }

            return result;
        }

        public ViewerTilePresentation GetPresentationForSmoke()
        {
            var actions =
                GetActionGeometryForSmoke();

            return _layoutMode == ViewerLayoutMode.List
                ? new ViewerTilePresentation(
                    _label?.Text ?? string.Empty,
                    _listSecondary?.Text ?? string.Empty,
                    string.Empty,
                    actions.Count)
                : new ViewerTilePresentation(
                    _captionOverlay?.NameText ?? string.Empty,
                    _captionOverlay?.SizeText ?? string.Empty,
                    _captionOverlay?.OrganizationText ?? string.Empty,
                    actions.Count);
        }

        private void EnsureSelectionBadge()
        {
            if (_selectionBadge is not null)
            {
                return;
            }

            var badge =
                new Border
                {
                    Width = 20,
                    Height = 20,
                    CornerRadius = new CornerRadius(10),
                    Background = SelectedBorder,
                    HorizontalAlignment =
                        HorizontalAlignment.Left,
                    VerticalAlignment =
                        VerticalAlignment.Top,
                    Margin = new Thickness(8),
                    Child =
                        new Avalonia.Controls.Shapes.Path
                        {
                            Data =
                                Geometry.Parse(
                                    "M5 12.5l4 4L19 6.5"),
                            Stroke =
                                ViewerVisualTokens.Stage,
                            StrokeThickness = 2.2,
                            Stretch = Stretch.Uniform,
                            Width = 11,
                            Height = 11,
                            HorizontalAlignment =
                                HorizontalAlignment.Center,
                            VerticalAlignment =
                                VerticalAlignment.Center
                        }
                };

            _selectionBadge = badge;
            _gridLayers!.Children.Add(badge);
        }

        internal void InvalidateObservation(ViewerSession session)
        {
            if (!_isAttached || !ReferenceEquals(_session, session)) return;
            if (!session.IsObservationCurrent(_presentedObservationEpoch)
                || (_isLoading && !session.IsObservationCurrent(_pendingObservationEpoch)))
                StartLoad();
        }

        private void RejectStaleObservation(CancellationToken token)
        {
            if (token.IsCancellationRequested || !_isAttached) return;
            var current = _session.ObservationEpoch;
            if (!_session.IsObservationCurrent(_pendingObservationEpoch)
                || (current.HasValue && current != _retriedStaleObservationEpoch))
            {
                _retriedStaleObservationEpoch = current;
                StartLoad();
                return;
            }
            // A provider must not keep returning retired proof under the
            // same current request epoch. Fail closed rather than repeatedly
            // scheduling the same work or leaving a permanent loading tile.
            var failure = new IOException("Thumbnail source observation expired.");
            _session.NotifyTileLoadFailed(failure);
            ShowFailure(failure);
        }

        private void StartLoad()
        {
            CancelLoad();
            ClearFailure();
            _isLoading = true;
            _pendingObservationEpoch = _session.ObservationEpoch;
            _loadStartedAt = Stopwatch.GetTimestamp();
            var probe = _owner._coldDisplayProbe;
            var attempt = probe?.Begin(_index, "TileStart") ?? 0;
            _coldDisplayAttempt = attempt;
            if (attempt != 0 && probe is not null)
                probe.Record(_index, attempt, _owner._warmPresentations.ContainsKey(_index) ? "DescriptorPresent" : "DescriptorMissing");
            _owner._tileLoadsStarted++;
            _loadCancellation =
                new CancellationTokenSource();
            var token =
                _loadCancellation.Token;

            if (_owner.TryAcquireWarmPresentation(
                    _index,
                    out var warmAsset,
                    out var warmLease,
                    out var observationEpoch))
            {
                _presentedObservationEpoch = observationEpoch;
                _asset = warmAsset;
                probe?.Record(_index, attempt, "WarmHit", warmAsset.Id, warmAsset.SourceRevision);
                ReplaceBitmapLease(
                    warmLease);
                ApplyPresentation(
                    warmAsset);
                MarkReady();
                ReadyTimingForDiagnostics = new ViewerReadyTileTiming(
                    _index,
                    true,
                    Stopwatch.GetElapsedTime(_loadStartedAt).TotalMilliseconds,
                    0,
                    0,
                    0);
                _owner.RecordTileReady(
                    _loadStartedAt,
                    warm: true);
                _isLoading = false;

                var refresh =
                    RefreshWarmPresentationAsync(
                        token);
                _owner.TrackTileLoad(
                    refresh);
                return;
            }

            probe?.Record(_index, attempt, "WarmMiss");
            var load =
                LoadAsync(token, attempt);
            _owner.TrackTileLoad(load);
        }

        private void CancelLoad()
        {
            if (_isLoading && !_isReady)
            {
                _owner._tileLoadsCancelled++;
            }

            _owner._coldDisplayProbe?.Record(_index, _coldDisplayAttempt, "TileCancel");
            _coldDisplayAttempt = 0;
            _loadCancellation?.Cancel();
            _loadCancellation?.Dispose();
            _loadCancellation = null;
            _pendingObservationEpoch = null;
            _presentedObservationEpoch = null;
            ReadyTimingForDiagnostics = null;
            _isLoading = false;

            if (_isReady)
            {
                _isReady = false;
                _session.NotifyTileNotReady();
            }

            ReplaceBitmapLease(null);
        }

        private void EnsureFailureOverlay()
        {
            if (_failureOverlay is not null)
            {
                return;
            }

            var message =
                new TextBlock
                {
                    Text = "読み込めません",
                    Foreground =
                        ViewerVisualTokens.Foreground,
                    FontSize =
                        ViewerVisualTokens.CaptionFontSize,
                    FontWeight =
                        FontWeight.SemiBold,
                    TextAlignment =
                        TextAlignment.Center,
                    VerticalAlignment =
                        VerticalAlignment.Center
                };

            var retry =
                new Button
                {
                    Content = "再試行",
                    MinWidth = 64,
                    MinHeight = 28,
                    Padding =
                        new Thickness(10, 4),
                    CornerRadius =
                        new CornerRadius(7),
                    Background =
                        ViewerVisualTokens.Surface,
                    Foreground =
                        ViewerVisualTokens.Foreground,
                    BorderBrush =
                        ViewerVisualTokens.BorderStrong,
                    BorderThickness =
                        new Thickness(1)
                };
            retry.Click +=
                (_, _) => RetryLoad();

            var panel =
                new StackPanel
                {
                    Orientation =
                        _layoutMode
                            == ViewerLayoutMode.List
                            ? Orientation.Horizontal
                            : Orientation.Vertical,
                    Spacing = 8,
                    HorizontalAlignment =
                        HorizontalAlignment.Center,
                    VerticalAlignment =
                        VerticalAlignment.Center
                };
            panel.Children.Add(message);
            panel.Children.Add(retry);

            var overlay =
                new Border
                {
                    Background =
                        ViewerVisualTokens.Overlay,
                    Padding =
                        new Thickness(8),
                    Child = panel,
                    IsVisible = false,
                    HorizontalAlignment =
                        HorizontalAlignment.Stretch,
                    VerticalAlignment =
                        VerticalAlignment.Stretch
                };

            _retryButton = retry;
            _failureOverlay = overlay;

            if (_layoutMode == ViewerLayoutMode.Grid)
            {
                _gridLayers!.Children.Add(overlay);
            }
            else
            {
                Grid.SetColumn(overlay, 1);
                _listPanel!.Children.Add(overlay);
            }
        }

        private void RetryLoad()
        {
            if (_isLoading)
            {
                return;
            }

            StartLoad();
        }

        private void ClearFailure()
        {
            _failureReason = null;
            ToolTip.SetTip(this, null);

            if (_failureOverlay is not null)
            {
                _failureOverlay.IsVisible = false;
            }

            if (_retryButton is not null)
            {
                _retryButton.IsEnabled = false;
            }
        }

        private void ShowFailure(
            Exception exception)
        {
            _isLoading = false;
            _failureReason =
                GetSafeFailureReason(exception);
            EnsureFailureOverlay();

            _failureOverlay!.IsVisible = true;
            _retryButton!.IsEnabled = true;
            ToolTip.SetTip(
                this,
                _failureReason);
            ToolTip.SetTip(
                _retryButton,
                $"{_failureReason} 再試行します。");

            if (_label is not null)
            {
                _label.Text =
                    _asset?.DisplayName
                    ?? "読み込めません";
                _listSecondary!.Text =
                    "読み込めません";
            }
            else
            {
                _captionOverlay!.SetText(
                    _asset?.DisplayName
                    ?? "読み込めません",
                    "読み込めません",
                    rating:
                        _asset?.Rating,
                    favorite:
                        _asset?.Favorite
                        ?? false);
            }
        }

        private static string GetSafeFailureReason(
            Exception exception) =>
            exception switch
            {
                FileNotFoundException
                    or DirectoryNotFoundException =>
                    "元画像が見つかりません。",
                UnauthorizedAccessException =>
                    "画像ファイルを読み取る権限がありません。",
                NotSupportedException =>
                    "この画像形式はサムネイル表示に対応していません。",
                InvalidDataException =>
                    "画像データをデコードできませんでした。",
                IOException =>
                    "画像ファイルを読み込めませんでした。",
                _ =>
                    "サムネイルの読み込みに失敗しました。"
            };

        internal void RetryForSmoke() =>
            RetryLoad();

        private void ReplaceBitmapLease(
            DecodedBitmapLease? next)
        {
            var previous = _bitmapLease;
            _bitmapLease = next;
            _coldDisplayDraw?.Retire();
            _coldDisplayDraw = null;
            _coldDisplayAssignedAttempt = 0;
            var probe = _owner._coldDisplayProbe;
            var attempt = _coldDisplayAttempt;
            if (next is not null && attempt != 0 && probe is { ObserveDraw: true }
                && _image.Source is null
                && _asset is { } drawAsset)
            {
                _coldDisplayDraw = new ViewerColdDisplayDrawImage(next.Bitmap, probe,
                    _index, attempt, drawAsset.Id, drawAsset.SourceRevision);
            }
            _image.Source = _coldDisplayDraw is not null ? _coldDisplayDraw : next?.Bitmap;
            if (next is not null && attempt != 0 && probe is not null && _asset is { } assignedAsset)
            {
                var matched = _coldDisplayDraw is null
                    ? ReferenceEquals(_image.Source, next.Bitmap)
                    : ReferenceEquals(_image.Source, _coldDisplayDraw);
                if (matched)
                {
                    _coldDisplayAssignedAttempt = attempt;
                    _coldDisplayDraw?.Seal();
                }
                probe.Record(_index, attempt, matched ? "TileAssigned" : "TileAssignmentMismatch",
                    assignedAsset.Id, assignedAsset.SourceRevision);
            }

            if (previous is not null)
            {
                _owner.ReleaseBitmapLeaseAfterComposition(
                    previous);
            }
        }

        private void ApplyPresentation(
            ViewerAsset asset, bool sourceUnavailable = false)
        {
            if (sourceUnavailable)
                ToolTip.SetTip(this, "元画像にアクセスできません。保存済みのキャッシュを表示しています。");
            if (_label is not null)
            {
                _label.Text =
                    asset.DisplayName;
                _listSecondary!.Text =
                    sourceUnavailable ? "元画像未確認 · キャッシュ" : FormatListSecondary(asset);
                return;
            }

            _captionOverlay!.SetText(
                asset.DisplayName,
                sourceUnavailable ? "元画像未確認 · キャッシュ" : FormatFileSize(asset.FileSize),
                asset.Rating,
                asset.Favorite);
        }

        private void MarkReady()
        {
            if (_isReady)
            {
                return;
            }

            _isReady = true;
            if (_asset is { } readyAsset)
                _owner._coldDisplayProbe?.Record(_index, _coldDisplayAttempt, "TileReady", readyAsset.Id, readyAsset.SourceRevision);
            _retriedStaleObservationEpoch = null;
            _session.NotifyTileReady();
        }

        private async Task RefreshWarmPresentationAsync(
            CancellationToken cancellationToken)
        {
            try
            {
                var asset =
                    await _session.GetAssetAsync(
                        _index,
                        cancellationToken)
                        .ConfigureAwait(false);

                await Dispatcher.UIThread.InvokeAsync(
                    () =>
                    {
                        cancellationToken
                            .ThrowIfCancellationRequested();
                        if (_asset is not { } warmAsset || !SameSource(warmAsset, asset)
                            || !_session.IsObservationCurrent(_presentedObservationEpoch))
                        {
                            _owner.UpdateWarmPresentationAsset(_index, asset);
                            StartLoad();
                            return;
                        }
                        _asset = asset;
                        _owner.UpdateWarmPresentationAsset(_index, asset);
                        ApplyPresentation(asset);
                    });
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                _session.NotifyTileLoadFailed(
                    exception);
            }
        }

        private async Task LoadAsync(
            CancellationToken cancellationToken,
            long probeAttempt)
        {
            DecodedBitmapLease? lease = null;

            try
            {
                var asset =
                    await _session.GetAssetAsync(
                        _index,
                        cancellationToken)
                        .ConfigureAwait(false);
                var afterMetadata = Stopwatch.GetTimestamp();
                var probe = _owner._coldDisplayProbe;
                probe?.Record(_index, probeAttempt, "TileMetadata", asset.Id, asset.SourceRevision);
                var thumbnail =
                    await _session.GetThumbnailAsync(
                        asset,
                        _owner.GetTilePriorityForSmoke(_index),
                        cancellationToken)
                        .ConfigureAwait(false);
                var afterSource = Stopwatch.GetTimestamp();
                probe?.Record(_index, probeAttempt, "TileSource", asset.Id, asset.SourceRevision);
                if (!_session.IsObservationCurrent(thumbnail.SessionObservationEpoch))
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        RejectStaleObservation(cancellationToken);
                    });
                    return;
                }
                lease =
                    await _session.BitmapCache
                        .AcquireAsync(
                            thumbnail,
                            cancellationToken)
                        .ConfigureAwait(false);
                var afterBitmap = Stopwatch.GetTimestamp();
                probe?.Record(_index, probeAttempt, "TileLease", asset.Id, asset.SourceRevision);

                await Dispatcher.UIThread.InvokeAsync(
                    () =>
                    {
                        cancellationToken
                            .ThrowIfCancellationRequested();

                        if (!_session.IsObservationCurrent(thumbnail.SessionObservationEpoch))
                        {
                            RejectStaleObservation(cancellationToken);
                            return;
                        }
                        var next = lease;
                        lease = null;
                        _presentedObservationEpoch = thumbnail.SessionObservationEpoch;
                        _asset = asset;
                        ClearFailure();
                        _owner.RememberWarmPresentation(
                            _index,
                            asset,
                            thumbnail);
                        ReplaceBitmapLease(next);
                        ApplyPresentation(asset, thumbnail.SourceUnavailable);
                        MarkReady();
                        ReadyTimingForDiagnostics = new ViewerReadyTileTiming(
                            _index,
                            false,
                            Stopwatch.GetElapsedTime(_loadStartedAt)
                                .TotalMilliseconds,
                            Stopwatch.GetElapsedTime(
                                _loadStartedAt,
                                afterMetadata).TotalMilliseconds,
                            Stopwatch.GetElapsedTime(
                                afterMetadata,
                                afterSource).TotalMilliseconds,
                            Stopwatch.GetElapsedTime(
                                afterSource,
                                afterBitmap).TotalMilliseconds,
                            thumbnail.SourceTimings,
                            thumbnail.SourceMetadata?.Format,
                            thumbnail.SourceMetadata is { } sourceInfo
                                ? (long)sourceInfo.RawWidth * sourceInfo.RawHeight
                                : 0,
                            asset.FileSize);
                        _owner.RecordTileReady(
                            _loadStartedAt,
                            warm: false,
                            metadataMilliseconds: Stopwatch.GetElapsedTime(
                                _loadStartedAt,
                                afterMetadata).TotalMilliseconds,
                            thumbnailMilliseconds: Stopwatch.GetElapsedTime(
                                afterMetadata,
                                afterSource).TotalMilliseconds,
                            bitmapMilliseconds: Stopwatch.GetElapsedTime(
                                afterSource,
                                afterBitmap).TotalMilliseconds);
                        _isLoading = false;
                    });
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                _session.NotifyTileLoadFailed(exception);
                await Dispatcher.UIThread.InvokeAsync(
                    () =>
                    {
                        if (!cancellationToken.IsCancellationRequested) ShowFailure(exception);
                    });
            }
            finally
            {
                lease?.Dispose();
            }
        }
    }
    internal static bool ResolveTileActionVisibilityForSmoke(
        ViewerLayoutMode layoutMode,
        bool selected,
        bool hovered,
        bool focused) =>
        ShouldShowTileActions(
            layoutMode,
            selected,
            hovered,
            focused);

    private static bool ShouldShowTileActions(
        ViewerLayoutMode layoutMode,
        bool selected,
        bool hovered,
        bool focused) =>
        // Selection must remain visible without permanently covering the
        // thumbnail with commands. Secondary actions are contextual: reveal
        // them on pointer hover or keyboard focus, and keep right-click as
        // the complete accelerator surface in both Grid and List modes.
        hovered
        || focused;

    internal static string ResolveTileVisualStateForSmoke(
        bool selected,
        bool hovered,
        bool pressed,
        bool focused) =>
        ResolveTileVisualState(
            selected,
            hovered,
            pressed,
            focused).ToString();

    private static ViewerTileVisualState ResolveTileVisualState(
        bool selected,
        bool hovered,
        bool pressed,
        bool focused) =>
        (selected, hovered, pressed, focused) switch
        {
            (true, true, _, _) =>
                ViewerTileVisualState.SelectedHover,
            (true, false, _, _) =>
                ViewerTileVisualState.Selected,
            (false, _, true, _) =>
                ViewerTileVisualState.Pressed,
            (false, true, false, _) =>
                ViewerTileVisualState.Hover,
            (false, false, false, true) =>
                ViewerTileVisualState.Focus,
            _ =>
                ViewerTileVisualState.Neutral
        };

    private enum ViewerTileVisualState
    {
        Neutral = 0,
        Hover = 1,
        Pressed = 2,
        Selected = 3,
        SelectedHover = 4,
        Focus = 5
    }

    private sealed record WarmPresentation(
        ViewerAsset Asset,
        string CacheIdentity,
        LinkedListNode<long> Node,
        long? SessionObservationEpoch);

    internal readonly record struct ViewerTilePresentation(
        string Primary,
        string Secondary,
        string Organization,
        int ActionCount);

    internal readonly record struct ViewerTileActionGeometry(
        Rect ButtonBounds,
        Rect IconBounds);

    public sealed class ViewerAssetContextRequestedEventArgs(
        long index,
        Control anchor)
        : EventArgs
    {
        public long Index { get; } = index;

        public Control Anchor { get; } =
            anchor
            ?? throw new ArgumentNullException(nameof(anchor));
    }

    private sealed class TileCaptionOverlay : Control
    {
        private static readonly IBrush CaptionGradient =
            ViewerVisualTokens.CaptionGradient;
        private static readonly IBrush MutedText =
            ViewerVisualTokens.MutedForeground;
        private static readonly IBrush BadgeBackground =
            ViewerVisualTokens.OverlaySoft;

        private readonly double _maxTextWidth;
        private FormattedText? _name;
        private FormattedText? _size;
        private FormattedText? _organization;

        public string NameText { get; private set; } =
            string.Empty;
        public string SizeText { get; private set; } =
            string.Empty;
        public string OrganizationText { get; private set; } =
            string.Empty;

        public TileCaptionOverlay(double tileWidth)
        {
            _maxTextWidth =
                Math.Max(1, tileWidth - 16);
            IsHitTestVisible = false;
        }

        public void SetText(
            string name,
            string size,
            int? rating,
            bool favorite)
        {
            NameText = name;
            SizeText = size;
            OrganizationText =
                FormatOrganizationCue(
                    rating,
                    favorite);

            _name =
                CreateText(
                    name,
                    ViewerVisualTokens.CaptionFontSize,
                    ViewerVisualTokens.Foreground,
                    FontWeight.Medium);
            _size =
                string.IsNullOrEmpty(size)
                    ? null
                    : CreateText(
                        size,
                        ViewerVisualTokens.CaptionFontSize,
                        MutedText,
                        FontWeight.Normal);

            _organization =
                string.IsNullOrEmpty(OrganizationText)
                    ? null
                    : CreateText(
                        OrganizationText,
                        ViewerVisualTokens.CaptionFontSize,
                        ViewerVisualTokens.Foreground,
                        FontWeight.SemiBold);
            InvalidateVisual();
        }

        private FormattedText CreateText(
            string text,
            double fontSize,
            IBrush foreground,
            FontWeight weight)
        {
            var formatted =
                new FormattedText(
                    text,
                    System.Globalization.CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight,
                    Typeface.Default,
                    fontSize,
                    foreground)
                {
                    MaxTextWidth = _maxTextWidth,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };
            formatted.SetFontWeight(weight);
            return formatted;
        }

        public override void Render(
            DrawingContext context)
        {
            base.Render(context);

            var height =
                Math.Min(74, Bounds.Height);
            var top =
                Math.Max(0, Bounds.Height - height);
            context.DrawRectangle(
                CaptionGradient,
                null,
                new Rect(
                    0,
                    top,
                    Bounds.Width,
                    height));

            if (_organization is not null)
            {
                var badgeWidth =
                    Math.Min(
                        Bounds.Width - 16,
                        _organization.Width + 12);
                context.DrawRectangle(
                    BadgeBackground,
                    null,
                    new Rect(
                        8,
                        8,
                        badgeWidth,
                        _organization.Height + 8));
                context.DrawText(
                    _organization,
                    new Point(14, 12));
            }

            if (_name is null)
            {
                return;
            }

            const double bottom = 8;
            const double lineGap = 1;
            var sizeHeight =
                _size?.Height
                ?? 0;
            var nameY =
                Math.Max(
                    top,
                    Bounds.Height
                    - bottom
                    - sizeHeight
                    - (sizeHeight > 0 ? lineGap : 0)
                    - _name.Height);
            context.DrawText(
                _name,
                new Point(8, nameY));

            if (_size is not null)
            {
                var sizeY =
                    Math.Max(
                        top,
                        Bounds.Height
                        - bottom
                        - _size.Height);
                context.DrawText(
                    _size,
                    new Point(8, sizeY));
            }
        }
    }

    private static string FormatListSecondary(
        ViewerAsset asset)
    {
        var slash =
            asset.RelativePath.LastIndexOf('/');
        var folder =
            slash > 0
                ? asset.RelativePath[..slash]
                : "ルート";
        var organization =
            FormatOrganizationCue(
                asset.Rating,
                asset.Favorite);

        return string.IsNullOrEmpty(organization)
            ? $"{folder}  ·  {FormatFileSize(asset.FileSize)}"
            : $"{folder}  ·  {FormatFileSize(asset.FileSize)}  ·  {organization}";
    }

    private static string FormatOrganizationCue(
        int? rating,
        bool favorite)
    {
        var parts = new List<string>(2);
        if (favorite)
        {
            parts.Add("♥");
        }

        if (rating is > 0)
        {
            parts.Add(
                new string(
                    '★',
                    Math.Clamp(
                        rating.Value,
                        1,
                        5)));
        }

        return string.Join(" ", parts);
    }

    private static string FormatFileSize(long bytes)
    {
        const double kib = 1024;
        const double mib = kib * 1024;
        const double gib = mib * 1024;

        return bytes switch
        {
            >= (long)gib =>
                $"{bytes / gib:F1} GB",
            >= (long)mib =>
                $"{bytes / mib:F1} MB",
            >= (long)kib =>
                $"{bytes / kib:F0} KB",
            _ =>
                $"{bytes} B"
        };
    }

}
