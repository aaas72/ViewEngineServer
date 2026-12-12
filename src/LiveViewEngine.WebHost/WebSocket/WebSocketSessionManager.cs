using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LiveViewEngine.Core;
using LiveViewEngine.Core.Data;
using LiveViewEngine.Core.Views;
using ViewEngineServer.WebApp.WebSocket.Dto;

namespace ViewEngineServer.WebApp.WebSocket;

public sealed class WebSocketSessionManager
{
    private readonly IViewEngine _engine;
    private readonly ICollectionStore _store;
    private readonly WebSocketOutboundPublisher _publisher;
    private readonly ILogger<WebSocketSessionManager> _logger;
    private readonly WebSocketInboundOptions _inboundOptions;
    private readonly UniqueIdProvider _connectionIdProvider = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public WebSocketSessionManager(
        IViewEngine engine,
        ICollectionStore store,
        WebSocketOutboundPublisher publisher,
        ILogger<WebSocketSessionManager> logger,
        WebSocketInboundOptions? inboundOptions = null)
    {
        _engine = engine;
        _store = store;
        _publisher = publisher;
        _logger = logger;
        _inboundOptions = inboundOptions ?? new WebSocketInboundOptions();
    }

    public async Task HandleConnectionAsync(System.Net.WebSockets.WebSocket socket, CancellationToken ct)
    {
        var context = new ClientConnectionContext(_connectionIdProvider.Next());
        _publisher.Register(context.ConnectionId, socket);
        _logger.LogInformation("Client '{ConnectionId}' connected.", context.ConnectionId);

        var messageTooBig = false;
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var (status, buffer, length) = await ReceiveMessageAsync(socket, context, ct);
                if (status == ReceiveStatus.Closed)
                {
                    break;
                }

                if (status == ReceiveStatus.TooBig)
                {
                    // Closed in the finally block, once the outbound drain has stopped.
                    messageTooBig = true;
                    break;
                }

                WsInboundMessage? msg;
                try
                {
                    msg = JsonSerializer.Deserialize<WsInboundMessage>(
                        new ReadOnlySpan<byte>(buffer, 0, length), JsonOptions);
                }
                catch (JsonException ex)
                {
                    _logger.LogDebug(ex, "Invalid JSON from client '{ConnectionId}'.", context.ConnectionId);
                    continue;
                }
                finally
                {
                    ReturnIfPooled(context, buffer);
                }

                if (msg is null)
                {
                    continue;
                }

                await HandleMessageAsync(context, msg, ct);
            }
        }
        finally
        {
            var drained = _publisher.UnregisterAsync(context.ConnectionId);
            await _engine.SubscribeAsync(new UnsubscribeCommand { ConnectionId = context.ConnectionId },
                CancellationToken.None);

            // Let the frames already queued go out before the close frame, so the close never runs alongside a
            // send and the drain never sees a closing socket and aborts it.
            await drained;

            if (messageTooBig)
            {
                await CloseMessageTooBigAsync(socket, context);
            }
            else if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure,
                        "Disconnected", CancellationToken.None);
                }
                catch (WebSocketException) { /* already closed */ }
            }

            _logger.LogInformation("Client '{ConnectionId}' disconnected.", context.ConnectionId);
        }
    }

    private enum ReceiveStatus
    {
        Message,
        Closed,
        TooBig
    }

    // Assembles one message from its frames. The returned buffer is either context.Buffer or, for a message
    // that outgrew it, a pooled array the caller hands back through ReturnIfPooled.
    private async Task<(ReceiveStatus Status, byte[] Buffer, int Length)> ReceiveMessageAsync(
        System.Net.WebSockets.WebSocket socket,
        ClientConnectionContext context,
        CancellationToken ct)
    {
        var maxBytes = _inboundOptions.MaxMessageBytes;
        var buffer = context.Buffer;
        var length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    var grown = ArrayPool<byte>.Shared.Rent(
                        (int)Math.Min(Math.Min((long)buffer.Length * 2, (long)maxBytes + 1), Array.MaxLength));
                    buffer.AsSpan(0, length).CopyTo(grown);
                    ReturnIfPooled(context, buffer);
                    buffer = grown;
                }

                var result = await socket.ReceiveAsync(
                    new ArraySegment<byte>(buffer, length, buffer.Length - length), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    ReturnIfPooled(context, buffer);
                    return (ReceiveStatus.Closed, context.Buffer, 0);
                }

                length += result.Count;
                if (length > maxBytes)
                {
                    ReturnIfPooled(context, buffer);
                    return (ReceiveStatus.TooBig, context.Buffer, 0);
                }

                if (result.EndOfMessage)
                {
                    return (ReceiveStatus.Message, buffer, length);
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // WebSocketException: normal abrupt-close/reset. OperationCanceledException/
            // ObjectDisposedException: can surface here when WebSocketOutboundPublisher's
            // slow-client Fault() path calls Socket.Abort() to force this receive loop to
            // unblock and run the cleanup in HandleConnectionAsync - not just from `ct` cancellation.
            _logger.LogDebug(ex, "Receive error for client '{ConnectionId}'.", context.ConnectionId);
            ReturnIfPooled(context, buffer);
            return (ReceiveStatus.Closed, context.Buffer, 0);
        }
    }

    private static void ReturnIfPooled(ClientConnectionContext context, byte[] buffer)
    {
        if (!ReferenceEquals(buffer, context.Buffer))
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task CloseMessageTooBigAsync(System.Net.WebSockets.WebSocket socket, ClientConnectionContext context)
    {
        _logger.LogWarning(
            "Client '{ConnectionId}' sent a message over {MaxBytes} bytes; closing.",
            context.ConnectionId,
            _inboundOptions.MaxMessageBytes);
        try
        {
            // CloseOutputAsync, not CloseAsync: don't wait on a client that may still be streaming the message.
            await socket.CloseOutputAsync(
                WebSocketCloseStatus.MessageTooBig,
                $"Message exceeds {_inboundOptions.MaxMessageBytes} bytes.",
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "Close error for client '{ConnectionId}'.", context.ConnectionId);
        }
    }

    private async Task HandleMessageAsync(ClientConnectionContext context, WsInboundMessage msg, CancellationToken ct)
    {
        var messageFormat = ResolveMessageFormat(msg.MessageFormat);

        var command = MapCommand(
            context,
            msg,
            out var clientSubscriptionId);
        if (command is null)
        {
            _logger.LogDebug(
                "Ignored '{Type}' message from client '{ConnectionId}'.", msg.Type, context.ConnectionId);
            return;
        }

        if (command is SubscribeCommand subscribe && clientSubscriptionId > 0)
        {
            _publisher.ConfigureSubscription(
                context.ConnectionId,
                clientSubscriptionId,
                messageFormat,
                snapshotActive: subscribe.SendSnapshot);
        }

        bool snapshotBegan = false;
        Action? onBeforeProcess = null;
        if (command is UpdateViewCommand { SnapshotMode: not SnapshotMode.No } && clientSubscriptionId > 0)
        {
            onBeforeProcess = () =>
            {
                snapshotBegan = true;
                _publisher.BeginViewportSnapshot(context.ConnectionId, command.SubscriptionId);
            };
        }

        IReadOnlyList<ViewDelta> events;
        try
        {
            events = await _engine.SubscribeAsync(command, onBeforeProcess, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Invalid client input comes back as a SubscriptionRejectedDelta, so anything thrown here is a server
            // fault. Answer this one message and keep the connection, rather than dropping every subscription on it.
            _logger.LogError(
                ex,
                "Failed to process '{Type}' for client '{ConnectionId}', subscription {SubscriptionId}.",
                msg.Type,
                context.ConnectionId,
                command.SubscriptionId);
            events = command is UnsubscribeCommand
                ? []
                :
                [
                    new SubscriptionRejectedDelta
                    {
                        ViewId = command.EffectiveSubscriptionKey.ToString(),
                        CollectionId = (command as SubscribeCommand)?.View.CollectionId ?? string.Empty,
                        Reason = RejectionReasons.InternalError,
                        Message = "The server failed to process the request."
                    }
                ];
        }
        catch
        {
            if (snapshotBegan)
            {
                _publisher.CancelSnapshot(context.ConnectionId, command.SubscriptionId);
            }

            throw;
        }

        if (command is SubscribeCommand or UpdateViewCommand && events is [SubscriptionRejectedDelta rejected])
        {
            // onBeforeProcess may already have called BeginViewportSnapshot (it runs before the engine's checks,
            // on the runtime worker): undo that, or IsSnapshotActive stays stuck true and every later live delta
            // buffers forever unread.
            if (snapshotBegan)
            {
                _publisher.CancelSnapshot(context.ConnectionId, command.SubscriptionId);
            }

            // A refused subscribe, an update for a subscription the engine no longer has, and a server fault (the
            // engine rolls the subscription back) all end the subscription: subscriptionRejected/ERR, which
            // clients treat as terminal. Any other refused update leaves the subscription and its previous view
            // running, so it gets the distinct, non-terminal updateRejected/UERR instead. The engine checks
            // collection existence atomically with the runtime lookup it dispatches on, so a subscribe rejection
            // can't race a concurrent collection create.
            var terminal = command is SubscribeCommand ||
                rejected.Reason is RejectionReasons.SubscriptionNotFound or RejectionReasons.InternalError;
            if (terminal)
            {
                context.ActiveSubscriptionIds.Remove(clientSubscriptionId);
                _publisher.RemoveSubscription(context.ConnectionId, clientSubscriptionId);
                await _publisher.PublishSubscriptionRejectedAsync(
                    context.ConnectionId,
                    messageFormat,
                    new SubscriptionRejectedPayload
                    {
                        SubscriptionId = clientSubscriptionId,
                        Reason = rejected.Reason,
                        Message = rejected.Message ?? $"Collection '{rejected.CollectionId}' does not exist."
                    },
                    ct);
                return;
            }

            await _publisher.PublishUpdateRejectedAsync(
                context.ConnectionId,
                messageFormat,
                new SubscriptionRejectedPayload
                {
                    SubscriptionId = command.SubscriptionId,
                    Reason = rejected.Reason,
                    Message = rejected.Message ?? "The requested view update was rejected."
                },
                ct);
            return;
        }

        if (snapshotBegan && events.Count == 0)
        {
            _publisher.CancelSnapshot(context.ConnectionId, command.SubscriptionId);
        }

        if (command is SubscribeCommand subscribeCommand && clientSubscriptionId > 0)
        {
            var originalEvents = events;
            var start = TryExtractSnapshotStart(events, out var snapshotEvents);
            var snapshotFollows = start is not null;
            await _publisher.PublishSubscriptionAcceptedAsync(
                context.ConnectionId,
                messageFormat,
                new SubscriptionAcceptedPayload
                {
                    SubscriptionId = clientSubscriptionId,
                    Fields = ResolvePayloadFieldNames(
                        subscribeCommand.View.CollectionId,
                        originalEvents,
                        subscribeCommand.View.Fields),
                    SnapshotFollows = snapshotFollows,
                    StartIndex = start?.StartIndex ?? subscribeCommand.StartIndex,
                    TotalCount = start?.TotalCount ?? -1
                },
                ct);
            events = snapshotEvents ?? events;
        }

        if (events.Count > 0)
        {
            await _publisher.PublishAsync(
                [new SubscriberTarget(context.ConnectionId, command.SubscriptionId)],
                events,
                ct);
        }

        if (command is UnsubscribeCommand && clientSubscriptionId > 0)
        {
            context.ActiveSubscriptionIds.Remove(clientSubscriptionId);
            _publisher.RemoveSubscription(context.ConnectionId, clientSubscriptionId);
        }
    }

    private static SubscriptionCommand? MapCommand(
        ClientConnectionContext context,
        WsInboundMessage msg,
        out int clientSubscriptionId)
    {
        clientSubscriptionId = 0;

        return msg.Type?.ToLowerInvariant() switch
        {
            "subscribe" => CreateSubscribeCommand(
                context,
                msg,
                out clientSubscriptionId),
            "updateview" => TryCreateExistingCommand(
                context,
                msg,
                out clientSubscriptionId,
                static (connId, subscriptionId, inbound) => new UpdateViewCommand
                {
                    ConnectionId = connId,
                    SubscriptionId = subscriptionId,
                    StartIndex = inbound.StartIndex,
                    PageSize = inbound.PageSize,
                    SortColumn = inbound.SortColumn,
                    SortAscending = inbound.SortAscending,
                    Filters = MapFilters(inbound.Filters),
                    Fields = inbound.Fields,
                    SnapshotMode = ResolveSnapshotMode(inbound, SnapshotMode.Delta)
                }),
            "setviewport" => TryCreateExistingCommand(
                context,
                msg,
                out clientSubscriptionId,
                static (connId, subscriptionId, inbound) => new UpdateViewCommand
                {
                    ConnectionId = connId,
                    SubscriptionId = subscriptionId,
                    StartIndex = inbound.StartIndex,
                    PageSize = inbound.PageSize,
                    SnapshotMode = ResolveSnapshotMode(inbound, SnapshotMode.Delta)
                }),
            "unsubscribe" => TryCreateExistingCommand(
                context,
                msg,
                out clientSubscriptionId,
                static (connId, subscriptionId, _) => new UnsubscribeCommand
                {
                    ConnectionId = connId,
                    SubscriptionId = subscriptionId
                }),
            _ => null
        };
    }

    private static SubscribeCommand CreateSubscribeCommand(
        ClientConnectionContext context,
        WsInboundMessage msg,
        out int clientSubscriptionId)
    {
        clientSubscriptionId = context.SubscriptionIdProvider.Next();
        while (!context.ActiveSubscriptionIds.Add(clientSubscriptionId))
        {
            clientSubscriptionId = context.SubscriptionIdProvider.Next();
        }

        return BuildSubscribeCommand(context.ConnectionId, clientSubscriptionId, msg);
    }

    private static SubscriptionCommand? TryCreateExistingCommand(
        ClientConnectionContext context,
        WsInboundMessage msg,
        out int clientSubscriptionId,
        Func<int, int, WsInboundMessage, SubscriptionCommand> factory)
    {
        if (msg.SubscriptionId is not { } requestedSubscriptionId ||
            !context.ActiveSubscriptionIds.Contains(requestedSubscriptionId))
        {
            clientSubscriptionId = 0;
            return null;
        }

        clientSubscriptionId = requestedSubscriptionId;
        return factory(context.ConnectionId, clientSubscriptionId, msg);
    }

    private static SubscribeCommand BuildSubscribeCommand(
        int connectionId,
        int subscriptionId,
        WsInboundMessage msg)
    {
        return new SubscribeCommand
        {
            ConnectionId = connectionId,
            SubscriptionId = subscriptionId,
            StartIndex = msg.StartIndex ?? 0,
            PageSize = msg.PageSize,
            SendSnapshot = msg.SendSnapshot ?? true,
            View = new ViewDefinition
            {
                CollectionId = msg.CollectionId ?? string.Empty,
                FilterPresetId = msg.FieldPresetId,
                SortColumn = msg.SortColumn,
                SortAscending = msg.SortAscending ?? true,
                Filters = MapFilters(msg.Filters) ?? [],
                Fields = msg.Fields
            }
        };
    }

    // Runs before the engine call's exception handler, so it must not throw on client JSON: a null entry
    // ("filters":[null]) maps to a filter with no field, which the runtime rejects as invalid_request.
    private static List<FilterSpec>? MapFilters(List<WsFilterDto?>? filters) =>
        filters?.Select(static f => new FilterSpec(
            f?.Field ?? string.Empty,
            Enum.TryParse<FilterOperator>(f?.Operator, ignoreCase: true, out var op) ? op : FilterOperator.Eq,
            f?.Value)).ToList();

    private static SnapshotMode ResolveSnapshotMode(WsInboundMessage msg, SnapshotMode defaultMode)
    {
        if (!string.IsNullOrWhiteSpace(msg.SnapshotMode) &&
            Enum.TryParse<SnapshotMode>(msg.SnapshotMode, ignoreCase: true, out var parsedMode))
        {
            return parsedMode;
        }

        if (msg.SendSnapshot.HasValue)
        {
            return msg.SendSnapshot.Value ? SnapshotMode.Full : SnapshotMode.No;
        }

        return defaultMode;
    }

    private static SnapshotStartDelta? TryExtractSnapshotStart(
        IReadOnlyList<ViewDelta> events,
        out IReadOnlyList<ViewDelta>? remainingEvents)
    {
        if (events.Count == 0 || events[0] is not SnapshotStartDelta start)
        {
            remainingEvents = null;
            return null;
        }

        remainingEvents = events.Skip(1).ToArray();
        return start;
    }

    private IReadOnlyList<string> ResolvePayloadFieldNames(
        string collectionId,
        IReadOnlyList<ViewDelta> events,
        IReadOnlyList<string>? requestedFields)
    {
        if (events.FirstOrDefault() is SnapshotStartDelta start)
        {
            var visibleFieldIndexes = start.VisibleFieldIndexes;
            return start.Schema.Fields
                .Where((_, index) => visibleFieldIndexes?.Contains(index) == true && index != CollectionSchema.PrimaryKeyIndex)
                .Select(static field => field.Name)
                .ToArray();
        }

        if (_store.TryGet(collectionId, out var collection) && collection is not null)
        {
            return ResolveCanonicalFieldNames(collection.Schema, requestedFields);
        }

        if (requestedFields is not null)
        {
            return requestedFields;
        }

        return [];
    }

    private static IReadOnlyList<string> ResolveCanonicalFieldNames(
        CollectionSchema schema,
        IReadOnlyList<string>? requestedFields)
    {
        if (requestedFields is null || requestedFields.Count == 0)
        {
            return schema.Fields
                .Where(static field => field.FieldIndex != CollectionSchema.PrimaryKeyIndex)
                .Select(static field => field.Name)
                .ToArray();
        }

        var requested = new HashSet<string>(requestedFields, StringComparer.OrdinalIgnoreCase);
        return schema.Fields
            .Where(field => field.FieldIndex != CollectionSchema.PrimaryKeyIndex && requested.Contains(field.Name))
            .Select(static field => field.Name)
            .ToArray();
    }

    private static OutboundMessageFormat ResolveMessageFormat(string? rawFormat)
    {
        return rawFormat?.Equals("json", StringComparison.OrdinalIgnoreCase) == true
            ? OutboundMessageFormat.Json
            : OutboundMessageFormat.Compact;
    }
}