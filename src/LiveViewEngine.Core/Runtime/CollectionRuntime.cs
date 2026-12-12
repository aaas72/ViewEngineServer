using System.Diagnostics;
using LiveViewEngine.Core.Data;
using LiveViewEngine.Core.DataIngest;
using LiveViewEngine.Core.Runtime.WorkEvents;
using LiveViewEngine.Core.Views;

namespace LiveViewEngine.Core.Runtime;

public sealed class CollectionRuntime : IDisposable
{
    private readonly CollectionWorker _worker = new();
    private readonly Dictionary<ViewKey, SharedView> _sharedViews = new();
    private readonly Dictionary<SubscriptionKey, ViewportState> _viewports = new();
    private readonly Lock _subscriptionsByConnectionLock = new();
    private readonly Dictionary<int, HashSet<int>> _subscriptionsByConnection = [];
    private readonly SortIndexRegistry _sortIndexRegistry = new();
    // Interning field projections to an int lets the per-mutation grouping key stay free of heap
    // references. Clients pick arbitrary field subsets over a schema of unbounded width, so entries
    // are ref-counted by live viewport and dropped on detach rather than kept for the collection's
    // lifetime. Assigned on the worker thread only.
    private readonly Dictionary<int[], ProjectionEntry> _projectionIds = new(ProjectionComparer.Instance);
    // Starts at 1 so 0 stays reserved for ViewportState.ProjectionId's default. Since the id is now
    // the only thing separating field sets in FastPathGroupKey, a viewport that reached propagation
    // without being interned would otherwise group with whichever projection was interned first and
    // be handed a delta projected for different fields. Unreachable today - there is one construction
    // site - but free to make impossible.
    private int _nextProjectionId = 1;
    // Both capabilities are only ever touched from this runtime's single-threaded worker
    // (HandleSubscribe, RegisterFilterPreset) - never from ViewEngine's calling thread directly -
    // so their internal state (e.g. FilteringCapability's preset registry) needs no extra locking.
    private readonly ISortingCapability _sortingCapability;
    private readonly IFilteringCapability _filteringCapability;
    private readonly IViewEngineMetrics? _metrics;
    private readonly LiveViewEngineOptions _options;
    private int _activeSubscriptionCount;
    private int _activeSharedViewCount;

    public CollectionRuntime(RowCollection collection, IViewEngineMetrics? metrics, LiveViewEngineOptions? options = null)
    {
        Collection = collection;
        _metrics = metrics;
        _options = options ?? new LiveViewEngineOptions();
        _sortingCapability = new SortingCapability(_options.SortingEnabled);
        _filteringCapability = new FilteringCapability(_options.FilteringEnabled);
        _propagator = new MutationPropagator();
        _worker.Start();
        if (_options.EagerIndexing)
        {
            EagerlyInitializeIndexes();
        }
    }

    public RowCollection Collection { get; }
    private readonly MutationPropagator _propagator;

    public int ActiveSubscriptionCount => Volatile.Read(ref _activeSubscriptionCount);
    public int ActiveSharedViewCount => Volatile.Read(ref _activeSharedViewCount);
    public int SortIndexCount => _sortIndexRegistry.Count;
    internal int InternedProjectionCount => _projectionIds.Count;
    public int WorkerQueueLength => _worker.QueuedCount;

    public IEnumerable<(string CollectionId, string FieldName, int RefCount)> GetActiveTypedColumns()
    {
        var collectionId = Collection.Schema.CollectionName;
        foreach (var (fieldName, refCount) in Collection.GetActiveTypedColumns())
        {
            yield return (collectionId, fieldName, refCount);
        }
    }

    public Task<T> EnqueueAsync<T>(IWorkItem<T> work, CancellationToken ct = default) =>
        _worker.EnqueueAsync(work, ct);

    public bool TryGetCollectionIdForConnection(int connectionId, out string? collectionId)
    {
        lock (_subscriptionsByConnectionLock)
        {
            if (_subscriptionsByConnection.ContainsKey(connectionId))
            {
                collectionId = Collection.Schema.CollectionName;
                return true;
            }
        }

        collectionId = null;
        return false;
    }

    public MutationResult HandleUpsert(UpsertRowCommand command)
    {
        var started = Stopwatch.GetTimestamp();
        var rowAlreadyExisted = Collection.TryGetRowIndex(command.Key, out int existingRowIndex);

        try
        {
            if (rowAlreadyExisted)
            {
                foreach (var sortIndex in _sortIndexRegistry.GetAllForCollection(Collection.Schema.CollectionName))
                {
                    sortIndex.CaptureOldValue(existingRowIndex);
                }
            }

            var mutation = Collection.AddOrUpdate(command.Key, command.Fields);
            List<(IReadOnlyList<ViewDelta>, List<SubscriberTarget>)>? groups = null;
            if (_sortIndexRegistry.Count > 0)
            {
                groups = _propagator.Propagate(
                    Collection,
                    _sharedViews,
                    _viewports,
                    _sortIndexRegistry.GetAllForCollection(Collection.Schema.CollectionName),
                    mutation,
                    isDelete: false);
            }

            return new MutationResult(IngestResult.Ok(), groups);
        }
        finally
        {
            var durationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (rowAlreadyExisted)
            {
                _metrics?.RecordUpdate(durationMs, Collection.Schema.CollectionName);
            }
            else
            {
                _metrics?.RecordInsert(durationMs, Collection.Schema.CollectionName);
            }
        }
    }

    public MutationResult HandleDelete(DeleteRowCommand command)
    {
        var rowAlreadyExisted = Collection.TryGetRowIndex(command.Key, out int existingRowIndex);
        if (rowAlreadyExisted)
        {
            foreach (var sortIndex in _sortIndexRegistry.GetAllForCollection(Collection.Schema.CollectionName))
            {
                sortIndex.CaptureOldValue(existingRowIndex);
            }
        }

        var mutation = Collection.Delete(command.Key);
        if (mutation is null)
        {
            return new MutationResult(IngestResult.Ok(), null);
        }

        List<(IReadOnlyList<ViewDelta>, List<SubscriberTarget>)>? groups = null;
        if (_sortIndexRegistry.Count > 0)
        {
            groups = _propagator.Propagate(
                Collection,
                _sharedViews,
                _viewports,
                _sortIndexRegistry.GetAllForCollection(Collection.Schema.CollectionName),
                mutation,
                isDelete: true);
        }

        return new MutationResult(IngestResult.Ok(), groups);
    }

    public IReadOnlyList<ViewDelta> HandleSubscribe(SubscribeCommand command)
    {
        var subscriptionKey = command.EffectiveSubscriptionKey;

        var (effectiveFilters, unknownPreset) = _filteringCapability.ResolveEffectiveFilters(command.View);
        if (unknownPreset)
        {
            return [];
        }

        var rejection = _sortingCapability.Validate(command.View) ?? _filteringCapability.Validate(effectiveFilters);
        if (rejection is not null)
        {
            return [new SubscriptionRejectedDelta
            {
                ViewId = subscriptionKey.ToString(),
                CollectionId = command.View.CollectionId,
                Reason = rejection.Value.Reason,
                Message = rejection.Value.Message
            }];
        }

        foreach (var filter in effectiveFilters)
        {
            // Filters come straight from client JSON, so a missing or blank field name is possible. FilterSet.Create
            // would skip such a filter and serve an unfiltered view, so refuse it instead.
            if (string.IsNullOrWhiteSpace(filter.FieldName))
            {
                return [new SubscriptionRejectedDelta
                {
                    ViewId = subscriptionKey.ToString(),
                    CollectionId = command.View.CollectionId,
                    Reason = RejectionReasons.InvalidRequest,
                    Message = "Every filter needs a field."
                }];
            }
        }

        int[] selectedFieldIndexes;
        if (command.View.Fields is { Count: 0 })
        {
            selectedFieldIndexes = [CollectionSchema.PrimaryKeyIndex];
        }
        else if (!TryResolveVisibleFieldIndexes(command.View, out selectedFieldIndexes, out var unknownField))
        {
            return [new SubscriptionRejectedDelta
            {
                ViewId = subscriptionKey.ToString(),
                CollectionId = command.View.CollectionId,
                Reason = RejectionReasons.InvalidRequest,
                Message = $"Unknown field '{unknownField}' for collection '{Collection.Schema.CollectionName}'."
            }];
        }

        if (_viewports.TryGetValue(subscriptionKey, out var existingViewport))
        {
            DetachSubscription(existingViewport);
            if (_viewports.Remove(subscriptionKey))
            {
                DecrementActiveSubscriptionCount();
            }

            RemoveConnectionSubscription(existingViewport);
        }

        var viewKey = new ViewKey(
            command.View.CollectionId,
            command.View.FilterPresetId,
            command.View.SortColumn,
            command.View.SortAscending,
            effectiveFilters);
        var (view, sortIndexKey, sortIndexRegistry) = GetOrCreateSharedView(viewKey);
        sortIndexRegistry.UnflagForRemoval(sortIndexKey);
        view.AddSubscriber(subscriptionKey);
        view.PositionIndex.IncrementSubscribers();

        var normalizedStart = Math.Max(0, command.StartIndex);
        var viewport = new ViewportState
        {
            SubscriptionKey = subscriptionKey,
            View = command.View,
            ViewKey = viewKey,
            StartIndex = normalizedStart,
            PageSize = command.PageSize,
            VisibleColumns = FieldMask.From(selectedFieldIndexes.AsSpan(), Collection.Schema.Fields.Count),
            SelectedFieldIndexes = selectedFieldIndexes,
            ProjectionId = InternProjection(selectedFieldIndexes)
        };
        _viewports[subscriptionKey] = viewport;
        IncrementActiveSubscriptionCount();
        AddConnectionSubscription(viewport);

        if (!command.SendSnapshot)
        {
            return [];
        }

        return BuildStreamingSnapshotDeltas(
            subscriptionKey.ToString(),
            view,
            normalizedStart,
            command.PageSize,
            selectedFieldIndexes);
    }

    public IReadOnlyList<ViewDelta> HandleUpdateView(UpdateViewCommand command)
    {
        if (!_viewports.TryGetValue(command.EffectiveSubscriptionKey, out var viewport))
        {
            return [new SubscriptionRejectedDelta
            {
                ViewId = command.EffectiveSubscriptionKey.ToString(),
                CollectionId = Collection.Schema.CollectionName,
                Reason = RejectionReasons.SubscriptionNotFound,
                Message = $"Subscription '{command.EffectiveSubscriptionKey}' was not found."
            }];
        }

        if (!TryBuildUpdatedView(viewport.View, command, out var nextView))
        {
            if (!TryGetSharedView(viewport.ViewKey, out var view))
            {
                return [];
            }

            var newStartIndex = Math.Max(0, command.StartIndex ?? viewport.StartIndex);
            var newPageSize = command.PageSize ?? viewport.PageSize;

            if (command.SnapshotMode == SnapshotMode.Full)
            {
                viewport.StartIndex = newStartIndex;
                viewport.PageSize = newPageSize;
                return BuildStreamingSnapshotDeltas(
                    viewport.SubscriptionKey.ToString(),
                    view,
                    newStartIndex,
                    newPageSize,
                    viewport.SelectedFieldIndexes);
            }

            return command.SnapshotMode == SnapshotMode.No
                ? UpdateViewportState(
                    viewport,
                    newStartIndex,
                    newPageSize)
                : HandleViewportDelta(
                    viewport,
                    view,
                    newStartIndex,
                    newPageSize);
        }

        return HandleSubscribe(new SubscribeCommand
        {
            ConnectionId = command.ConnectionId,
            SubscriptionId = command.SubscriptionId,
            StartIndex = command.StartIndex ?? viewport.StartIndex,
            PageSize = command.PageSize ?? viewport.PageSize,
            SendSnapshot = command.SnapshotMode != SnapshotMode.No,
            View = nextView
        });
    }

    private IReadOnlyList<ViewDelta> HandleViewportDelta(
        ViewportState viewport,
        SharedView view,
        int startIndex,
        int? pageSize)
    {
        var oldStart = viewport.StartIndex;
        var oldPageSize = viewport.PageSize ?? Math.Max(0, view.GetTotalCount() - oldStart);

        viewport.StartIndex = startIndex;
        if (pageSize.HasValue)
        {
            viewport.PageSize = pageSize;
        }

        var newPageSize = pageSize ?? oldPageSize;
        var newEnd = startIndex + newPageSize;

        return BuildStreamingViewportDeltas(
            viewport,
            view,
            oldStart,
            oldPageSize,
            startIndex,
            newPageSize,
            newEnd);
    }

    private static IReadOnlyList<ViewDelta> UpdateViewportState(
        ViewportState viewport,
        int startIndex,
        int? pageSize)
    {
        viewport.StartIndex = startIndex;
        if (pageSize.HasValue)
        {
            viewport.PageSize = pageSize;
        }

        return [];
    }

    public IReadOnlyList<ViewDelta> HandleChangeViewport(ChangeViewportCommand command)
    {
        return HandleUpdateView(command);
    }

    private IReadOnlyList<ViewDelta> HandleViewportChange(
        ViewportState viewport,
        SharedView view,
        int startIndex,
        int? pageSize)
    {
        var oldStart = viewport.StartIndex;
        var oldPageSize = viewport.PageSize ?? 0;

        viewport.StartIndex = startIndex;
        if (pageSize.HasValue)
        {
            viewport.PageSize = pageSize;
        }

        var newStart = startIndex;
        var newPageSize = pageSize ?? oldPageSize;
        var newEnd = newStart + newPageSize;

        return BuildStreamingViewportDeltas(
            viewport,
            view,
            oldStart,
            oldPageSize,
            newStart,
            newPageSize,
            newEnd);
    }

    public IReadOnlyList<ViewDelta> HandleUnsubscribe(UnsubscribeCommand command)
    {
        if (command.SubscriptionId == 0)
        {
            var subscriptionIds = GetConnectionSubscriptionIds(command.ConnectionId);
            if (subscriptionIds.Length == 0)
            {
                return [];
            }

            foreach (var subscriptionId in subscriptionIds)
            {
                var subscriptionKey = new SubscriptionKey(command.ConnectionId, subscriptionId);
                if (!_viewports.Remove(subscriptionKey, out var viewportState))
                {
                    continue;
                }

                DecrementActiveSubscriptionCount();
                DetachSubscription(viewportState);
                RemoveConnectionSubscription(viewportState);
            }

            return [];
        }

        RemoveSubscription(command.EffectiveSubscriptionKey);
        return [];
    }

    // Removes exactly one subscription. Unlike HandleUnsubscribe, SubscriptionId 0 is an ordinary id here, not
    // "every subscription on the connection", so rolling back a failed subscription can't take its siblings with it.
    public IReadOnlyList<ViewDelta> RemoveSubscription(SubscriptionKey key)
    {
        if (!_viewports.Remove(key, out var viewport))
        {
            return [];
        }

        DecrementActiveSubscriptionCount();
        DetachSubscription(viewport);
        RemoveConnectionSubscription(viewport);
        return [];
    }

    public void Dispose()
    {
        _worker.Dispose();
    }

    internal async Task ReapOnceAsync(CancellationToken ct)
    {
        foreach (var (key, flaggedAt) in _sortIndexRegistry.GetFlagged())
        {
            if (DateTime.UtcNow - flaggedAt >= _options.StaleIndexGracePeriod)
            {
                await EnqueueAsync(new RemoveStaleIndexRuntimeWork(this, key), ct).ConfigureAwait(false);
            }
        }

        foreach (var (fieldIndex, flaggedAt) in Collection.GetPendingTypedColumnDeactivations())
        {
            if (DateTime.UtcNow - flaggedAt >= _options.StaleIndexGracePeriod)
            {
                await EnqueueAsync(new RemoveStaleTypedColumnRuntimeWork(this, fieldIndex), ct).ConfigureAwait(false);
            }
        }
    }

    internal bool RemoveStaleTypedColumn(int fieldIndex)
    {
        Collection.TryDeactivatePendingTypedColumn(fieldIndex);
        return true;
    }

    internal bool RemoveStaleIndex(SortIndexKey key)
    {
        if (!_sortIndexRegistry.TryGet(key, out var index) || index is null)
        {
            _sortIndexRegistry.UnflagForRemoval(key);
            return false;
        }

        if (index.SubscriberCount > 0)
        {
            _sortIndexRegistry.UnflagForRemoval(key);
            return false;
        }

        _sortIndexRegistry.Remove(key);
        _sortIndexRegistry.UnflagForRemoval(key);
        if (key.FieldIndex != SortIndexRegistry.NaturalOrderFieldIndex)
        {
            Collection.ReleaseTypedFieldRef(key.FieldIndex);
            Collection.TryDeactivatePendingTypedColumn(key.FieldIndex);
        }

        return true;
    }

    private (SharedView View, SortIndexKey SortIndexKey, SortIndexRegistry Registry) GetOrCreateSharedView(ViewKey viewKey)
    {
        var sortIndexKey = CreateSortIndexKey(Collection, viewKey, viewKey.CollectionId);
        var positionIndex = _sortIndexRegistry.GetOrCreate(sortIndexKey, Collection);
        if (!_sharedViews.TryGetValue(viewKey, out var view))
        {
            view = new SharedView(viewKey, Collection, positionIndex, _options);
            _sharedViews[viewKey] = view;
            IncrementActiveSharedViewCount();
        }

        return (view, sortIndexKey, _sortIndexRegistry);
    }

    private bool TryGetSharedView(ViewKey key, out SharedView view)
    {
        if (_sharedViews.TryGetValue(key, out var sharedView))
        {
            view = sharedView;
            return true;
        }

        view = null!;
        return false;
    }

    public IngestResult RegisterFilterPreset(string filterPresetId, IReadOnlyList<FilterSpec> filters) =>
        _filteringCapability.RegisterPreset(filterPresetId, filters, Collection.Schema);

    private static bool TryBuildUpdatedView(
        ViewDefinition current,
        UpdateViewCommand command,
        out ViewDefinition nextView)
    {
        bool hasChange = false;
        var normalizedFields = command.Fields is null
            ? current.Fields
            : command.Fields.Count > 0 ? command.Fields : null;
        var normalizedSortColumn = command.SortColumn ?? current.SortColumn;
        var normalizedSortAscending = command.SortAscending ?? current.SortAscending;
        var normalizedFilters = command.Filters ?? current.Filters;

        if (!string.Equals(normalizedSortColumn, current.SortColumn, StringComparison.Ordinal))
        {
            hasChange = true;
        }

        if (normalizedSortAscending != current.SortAscending)
        {
            hasChange = true;
        }

        if (!SequenceEqual(normalizedFilters, current.Filters))
        {
            hasChange = true;
        }

        if (!SequenceEqual(normalizedFields, current.Fields))
        {
            hasChange = true;
        }

        if (!hasChange)
        {
            nextView = current;
            return false;
        }

        nextView = new ViewDefinition
        {
            CollectionId = current.CollectionId,
            FilterPresetId = current.FilterPresetId,
            SortColumn = normalizedSortColumn,
            SortAscending = normalizedSortAscending,
            Filters = normalizedFilters,
            Fields = normalizedFields
        };
        return true;
    }

    private static bool SequenceEqual<T>(IReadOnlyList<T>? left, IReadOnlyList<T>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null || left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(left[i], right[i]))
            {
                return false;
            }
        }

        return true;
    }

    private void EagerlyInitializeIndexes()
    {
        var collectionId = Collection.Schema.CollectionName;
        _sortIndexRegistry.GetOrCreate(new SortIndexKey(collectionId, SortIndexRegistry.NaturalOrderFieldIndex), Collection);
        foreach (var field in Collection.Schema.Fields)
        {
            var key = new SortIndexKey(collectionId, field.FieldIndex);
            _sortIndexRegistry.GetOrCreate(key, Collection);
        }
    }

    private static SortIndexKey CreateSortIndexKey(RowCollection collection, ViewKey key, string sortCollectionId)
    {
        if (key.SortColumn is null)
        {
            // No sortColumn requested: use the cheap shared natural-order index instead of
            // falling back to a field-sorted (primary key) index — no tree-comparator field
            // reads, no reordering on update.
            return new SortIndexKey(sortCollectionId, SortIndexRegistry.NaturalOrderFieldIndex);
        }

        int sortFieldIndex = collection.Schema.GetFieldIndex(key.SortColumn);
        if (sortFieldIndex < 0)
        {
            sortFieldIndex = collection.Schema.PrimaryKey.FieldIndex;
        }

        return new SortIndexKey(sortCollectionId, sortFieldIndex);
    }

    private void AddConnectionSubscription(ViewportState viewport)
    {
        lock (_subscriptionsByConnectionLock)
        {
            if (!_subscriptionsByConnection.TryGetValue(viewport.SubscriptionKey.ConnectionId, out var subscriptions))
            {
                subscriptions = [];
                _subscriptionsByConnection[viewport.SubscriptionKey.ConnectionId] = subscriptions;
            }

            subscriptions.Add(viewport.SubscriptionKey.SubscriptionId);
        }
    }

    private void RemoveConnectionSubscription(ViewportState viewport)
    {
        lock (_subscriptionsByConnectionLock)
        {
            if (!_subscriptionsByConnection.TryGetValue(viewport.SubscriptionKey.ConnectionId, out var subscriptions))
            {
                return;
            }

            subscriptions.Remove(viewport.SubscriptionKey.SubscriptionId);
            if (subscriptions.Count == 0)
            {
                _subscriptionsByConnection.Remove(viewport.SubscriptionKey.ConnectionId);
            }
        }
    }

    private int[] GetConnectionSubscriptionIds(int connectionId)
    {
        lock (_subscriptionsByConnectionLock)
        {
            if (!_subscriptionsByConnection.TryGetValue(connectionId, out var subscriptions))
            {
                return [];
            }

            var result = new int[subscriptions.Count];
            subscriptions.CopyTo(result);
            return result;
        }
    }

    public bool ContainsSubscription(SubscriptionKey subscriptionKey)
    {
        lock (_subscriptionsByConnectionLock)
        {
            return _subscriptionsByConnection.TryGetValue(subscriptionKey.ConnectionId, out var subscriptions) &&
                   subscriptions.Contains(subscriptionKey.SubscriptionId);
        }
    }

    private void DetachSubscription(ViewportState viewport)
    {
        // Ahead of the missing-view bail-out below: the projection is owned by the viewport, not by
        // the shared view, so it has to be released even when the view is already gone.
        ReleaseProjection(viewport.SelectedFieldIndexes);

        if (!TryGetSharedView(viewport.ViewKey, out var view))
        {
            return;
        }

        view.RemoveSubscriber(viewport.SubscriptionKey);
        var positionIndex = view.PositionIndex;
        positionIndex.DecrementSubscribers();

        if (view.IsEmpty)
        {
            if (_sharedViews.Remove(viewport.ViewKey))
            {
                DecrementActiveSharedViewCount();
                view.Dispose();
            }
        }

        // The shared natural-order index is always cheap and reused across every no-sortColumn
        // view for the collection — never flag it for removal like a per-field SortIndex.
        if (positionIndex.SubscriberCount == 0 && positionIndex.FieldIndex != SortIndexRegistry.NaturalOrderFieldIndex)
        {
            _sortIndexRegistry.FlagForRemoval(new SortIndexKey(viewport.ViewKey.CollectionId, positionIndex.FieldIndex));
        }
    }

    private void IncrementActiveSubscriptionCount()
    {
        Interlocked.Increment(ref _activeSubscriptionCount);
        _metrics?.RecordActiveSubscriptionDelta(1, Collection.Schema.CollectionName);
    }

    private void DecrementActiveSubscriptionCount()
    {
        Interlocked.Decrement(ref _activeSubscriptionCount);
        _metrics?.RecordActiveSubscriptionDelta(-1, Collection.Schema.CollectionName);
    }

    private void IncrementActiveSharedViewCount()
    {
        Interlocked.Increment(ref _activeSharedViewCount);
        _metrics?.RecordActiveSharedViewDelta(1, Collection.Schema.CollectionName);
    }

    private void DecrementActiveSharedViewCount()
    {
        Interlocked.Decrement(ref _activeSharedViewCount);
        _metrics?.RecordActiveSharedViewDelta(-1, Collection.Schema.CollectionName);
    }

    // Subscribers grouped for a shared delta payload must agree on the projection's order, not just
    // its set, because the emitted delta carries one group member's SelectedFieldIndexes.
    private int InternProjection(int[] selectedFieldIndexes)
    {
        if (!_projectionIds.TryGetValue(selectedFieldIndexes, out var entry))
        {
            entry = new ProjectionEntry(_nextProjectionId++);
            _projectionIds[selectedFieldIndexes] = entry;
        }

        entry.RefCount++;
        return entry.Id;
    }

    // Called for every detach, including the replace half of a re-subscribe, so an id outlives only
    // the viewports actually projecting it.
    private void ReleaseProjection(int[] selectedFieldIndexes)
    {
        if (!_projectionIds.TryGetValue(selectedFieldIndexes, out var entry))
        {
            return;
        }

        if (--entry.RefCount <= 0)
        {
            _projectionIds.Remove(selectedFieldIndexes);
        }
    }

    private sealed class ProjectionEntry(int id)
    {
        public int Id { get; } = id;
        public int RefCount { get; set; }
    }

    private sealed class ProjectionComparer : IEqualityComparer<int[]>
    {
        public static ProjectionComparer Instance { get; } = new();

        public bool Equals(int[]? x, int[]? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && x.AsSpan().SequenceEqual(y));

        public int GetHashCode(int[] obj)
        {
            var hash = new HashCode();
            hash.AddBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(obj.AsSpan()));
            return hash.ToHashCode();
        }
    }

    private bool TryResolveVisibleFieldIndexes(ViewDefinition view, out int[] indexes, out string? unknownField)
    {
        unknownField = null;
        if (view.Fields is null || view.Fields.Count == 0)
        {
            indexes = new int[Collection.Schema.Fields.Count];
            for (var i = 0; i < indexes.Length; i++) { indexes[i] = i; }
            return true;
        }

        var requestedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fieldName in view.Fields)
        {
            // Fields comes straight from client JSON, so a null entry is possible.
            int fieldIndex = fieldName is null ? -1 : Collection.Schema.GetFieldIndex(fieldName);
            if (fieldIndex < 0)
            {
                unknownField = fieldName;
                indexes = [];
                return false;
            }

            requestedFields.Add(Collection.Schema.Fields[fieldIndex].Name);
        }

        requestedFields.Add(Collection.Schema.Fields[CollectionSchema.PrimaryKeyIndex].Name);
        indexes = new int[requestedFields.Count];
        var indexCount = 0;
        for (int i = 0; i < Collection.Schema.Fields.Count; i++)
        {
            if (requestedFields.Contains(Collection.Schema.Fields[i].Name))
            {
                indexes[indexCount++] = i;
            }
        }

        return true;
    }

    private IReadOnlyList<ViewDelta> BuildStreamingViewportDeltas(
        ViewportState viewport,
        SharedView view,
        int oldStart,
        int oldPageSize,
        int newStart,
        int newPageSize,
        int newEnd)
    {
        var overlapStart = Math.Max(oldStart, newStart);
        var overlapEnd = Math.Min(oldStart + oldPageSize, newEnd);
        var hasOverlap = overlapStart < overlapEnd;

        if (!hasOverlap)
        {
            return BuildStreamingSnapshotDeltas(
                viewport.SubscriptionKey.ToString(),
                view,
                newStart,
                newPageSize,
                viewport.SelectedFieldIndexes,
                isPartial: false);
        }

        var hasBeforeRange = newStart < overlapStart;
        var hasAfterRange = overlapEnd < newEnd;
        var viewId = viewport.SubscriptionKey.ToString();

        if (!hasBeforeRange && !hasAfterRange)
        {
            return
            [
                new SnapshotStartDelta
                {
                    ViewId = viewId,
                    Schema = Collection.Schema,
                    TotalCount = view.GetTotalCount(),
                    StartIndex = newStart,
                    IsPartial = false,
                    VisibleFieldIndexes = viewport.SelectedFieldIndexes
                },
                new EndOfSnapshotDelta
                {
                    ViewId = viewId,
                    VisibleFieldIndexes = viewport.SelectedFieldIndexes
                }
            ];
        }

        if (hasBeforeRange && !hasAfterRange)
        {
            return BuildStreamingSnapshotDeltas(viewId, view, newStart, overlapStart - newStart,
                viewport.SelectedFieldIndexes, isPartial: true);
        }

        if (!hasBeforeRange)
        {
            return BuildStreamingSnapshotDeltas(viewId, view, overlapEnd, newEnd - overlapEnd,
                viewport.SelectedFieldIndexes, isPartial: true);
        }

        var deltas = new List<ViewDelta>();
        deltas.AddRange(BuildStreamingSnapshotDeltas(viewId, view, newStart, overlapStart - newStart,
            viewport.SelectedFieldIndexes, isPartial: true));
        deltas.AddRange(BuildStreamingSnapshotDeltas(viewId, view, overlapEnd, newEnd - overlapEnd,
            viewport.SelectedFieldIndexes, isPartial: true));
        return deltas;
    }

    private IReadOnlyList<ViewDelta> BuildStreamingSnapshotDeltas(
        string viewId,
        SharedView view,
        int startIndex,
        int? pageSize,
        int[] selectedFieldIndexes,
        bool isPartial = false)
    {
        startIndex = Math.Max(0, startIndex);
        var deltas = new List<ViewDelta>
        {
            new SnapshotStartDelta
            {
                ViewId = viewId,
                Schema = Collection.Schema,
                TotalCount = view.GetTotalCount(),
                StartIndex = startIndex,
                IsPartial = isPartial,
                VisibleFieldIndexes = selectedFieldIndexes
            }
        };

        var batch = new string?[_options.SnapshotBatchSize][];
        var batchCount = 0;
        var batchStartRowNumber = startIndex;
        var globalRowNumber = startIndex;
        foreach (int rowIndex in view.EnumeratePageIndexes(startIndex, pageSize))
        {
            batch[batchCount++] = Collection.SelectRowValues(rowIndex, selectedFieldIndexes);
            globalRowNumber++;
            if (batchCount == _options.SnapshotBatchSize)
            {
                deltas.Add(CreateSnapshotRowsDelta(viewId, selectedFieldIndexes, batch, batchStartRowNumber, batchCount, isPartial));
                batch = new string?[_options.SnapshotBatchSize][];
                batchStartRowNumber = globalRowNumber;
                batchCount = 0;
            }
        }

        if (batchCount > 0)
        {
            deltas.Add(CreateSnapshotRowsDelta(viewId, selectedFieldIndexes, batch, batchStartRowNumber, batchCount, isPartial));
        }

        deltas.Add(new EndOfSnapshotDelta
        {
            ViewId = viewId,
            VisibleFieldIndexes = selectedFieldIndexes
        });
        return deltas;
    }

    private SnapshotRowsDelta CreateSnapshotRowsDelta(
        string viewId,
        int[] selectedFieldIndexes,
        string?[][] batch,
        int startRowNumber,
        int batchCount,
        bool isPartial = false)
    {
        return new SnapshotRowsDelta
        {
            ViewId = viewId,
            Schema = Collection.Schema,
            StartRowNumber = startRowNumber,
            Rows = batchCount == batch.Length ? batch : batch[..batchCount],
            VisibleFieldIndexes = selectedFieldIndexes,
            IsPartial = isPartial
        };
    }

}