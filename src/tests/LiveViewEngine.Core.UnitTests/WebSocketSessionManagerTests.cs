using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LiveViewEngine.Core;
using LiveViewEngine.Core.Data;
using LiveViewEngine.Core.DataIngest;
using Microsoft.Extensions.Logging.Abstractions;
using ViewEngineServer.WebApp.WebSocket;

namespace LiveViewEngine.Core.UnitTests;

public class WebSocketSessionManagerTests
{
    [Fact]
    public async Task HandleConnectionAsync_SubscribeForMissingCollection_SendsSubscriptionRejected()
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions { EagerIndexing = false });
        var publisher = new WebSocketOutboundPublisher(NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new ViewEngine(store, publisher, NullLogger<ViewEngine>.Instance, metrics);
        var manager = new WebSocketSessionManager(
            engine,
            store,
            publisher,
            NullLogger<WebSocketSessionManager>.Instance);
        var socket = new ScriptedWebSocket([
            "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"startIndex\":0,\"pageSize\":50,\"sendSnapshot\":true,\"messageFormat\":\"json\"}"
        ]);

        await manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessagesAsync(1);

        var rejected = socket.SentMessages
            .Select(static message => JsonDocument.Parse(message))
            .Select(static document => document.RootElement)
            .First(static root => root.GetProperty("type").GetString() == "subscriptionRejected");
        Assert.Equal("collection_not_found", rejected.GetProperty("reason").GetString());
        Assert.Contains("trades", rejected.GetProperty("message").GetString());
        Assert.DoesNotContain(socket.SentMessages,
            message => message.Contains("subscriptionAccepted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HandleConnectionAsync_SubscribeForMissingCollection_CompactFormat_SendsRejectionFrame()
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions { EagerIndexing = false });
        var publisher = new WebSocketOutboundPublisher(NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new ViewEngine(store, publisher, NullLogger<ViewEngine>.Instance, metrics);
        var manager = new WebSocketSessionManager(
            engine,
            store,
            publisher,
            NullLogger<WebSocketSessionManager>.Instance);
        var socket = new ScriptedWebSocket([
            "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"startIndex\":0,\"pageSize\":50,\"sendSnapshot\":true,\"messageFormat\":\"compact\"}"
        ]);

        await manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessagesAsync(1);

        Assert.Equal("ERR|1|collection_not_found|Collection 'trades' does not exist.", socket.SentMessages.Single());
    }

    [Fact]
    public async Task HandleConnectionAsync_SubscribeAfterCollectionCreatedFollowingRejection_SendsSubscriptionAccepted()
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions { EagerIndexing = false });
        var publisher = new WebSocketOutboundPublisher(NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new ViewEngine(store, publisher, NullLogger<ViewEngine>.Instance, metrics);
        var manager = new WebSocketSessionManager(
            engine,
            store,
            publisher,
            NullLogger<WebSocketSessionManager>.Instance);

        var socket = new ScriptedWebSocket(
            [
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"startIndex\":0,\"pageSize\":50,\"sendSnapshot\":true,\"messageFormat\":\"json\"}"
            ],
            closeAfterSentCount: 4); // subscriptionRejected + subscriptionAccepted + snapshotStart + eos

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessageTypeAsync("subscriptionRejected");

        await engine.IngestAsync(new CreateCollectionCommand
        {
            CollectionId = "trades",
            Schema = new CollectionSchema("trades", ["instrument"], [ScalarFieldType.String])
        });
        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t1",
            Fields = new Dictionary<string, string?> { ["instrument"] = "AAPL" }
        });

        socket.EnqueueInboundMessage(
            "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"startIndex\":0,\"pageSize\":50,\"sendSnapshot\":true,\"messageFormat\":\"json\"}");

        await socket.WaitForMessageTypeAsync("subscriptionAccepted");
        socket.Close();
        await handleTask;

        var messages = socket.SentMessages
            .Select(static m => JsonDocument.Parse(m).RootElement)
            .ToArray();

        var rejected = messages.Single(static m => m.GetProperty("type").GetString() == "subscriptionRejected");
        Assert.Equal(1, rejected.GetProperty("subscriptionId").GetInt32());

        var accepted = messages.Single(static m => m.GetProperty("type").GetString() == "subscriptionAccepted");
        Assert.Equal(2, accepted.GetProperty("subscriptionId").GetInt32());
        Assert.True(accepted.GetProperty("snapshotFollows").GetBoolean());
        Assert.Equal(1, accepted.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task HandleConnectionAsync_UpdateViewWithProjectedFields_SnapshotModeFull_EmitsSnapshotMetadata()
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions { EagerIndexing = false });
        var publisher = new WebSocketOutboundPublisher(NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new ViewEngine(store, publisher, NullLogger<ViewEngine>.Instance, metrics);
        var manager = new WebSocketSessionManager(
            engine,
            store,
            publisher,
            NullLogger<WebSocketSessionManager>.Instance);

        await engine.IngestAsync(new CreateCollectionCommand
        {
            CollectionId = "trades",
            Schema = new CollectionSchema("trades", ["symbol", "status", "amount"],
                [ScalarFieldType.String, ScalarFieldType.String, ScalarFieldType.Decimal])
        });
        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t1",
            Fields = new Dictionary<string, string?>
            {
                ["symbol"] = "AAPL",
                ["status"] = "open",
                ["amount"] = "100"
            }
        });

        var socket = new ScriptedWebSocket([
            "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"fields\":[\"symbol\",\"status\"],\"startIndex\":0,\"pageSize\":50,\"sendSnapshot\":true,\"messageFormat\":\"compact\"}",
            "{\"type\":\"updateview\",\"subscriptionId\":1,\"startIndex\":0,\"pageSize\":50,\"fields\":[\"status\",\"amount\"],\"messageFormat\":\"compact\",\"snapshotMode\":\"full\"}"
        ], closeAfterSentCount: 6);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessageTypeAsync("eos");
        socket.Close();
        await handleTask;

        var snapshotStarts = socket.SentMessages
            .Where(message => message.StartsWith("P|", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal("P|1|0|1|status|amount", snapshotStarts[^1]);
    }

    [Fact]
    public async Task HandleConnectionAsync_UpdateViewViewportExpansionWithoutSendSnapshot_SendsOnlyMissingCompactRows()
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions { EagerIndexing = false });
        var publisher = new WebSocketOutboundPublisher(NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new ViewEngine(store, publisher, NullLogger<ViewEngine>.Instance, metrics);
        var manager = new WebSocketSessionManager(
            engine,
            store,
            publisher,
            NullLogger<WebSocketSessionManager>.Instance);

        await engine.IngestAsync(new CreateCollectionCommand
        {
            CollectionId = "trades",
            Schema = new CollectionSchema("trades", ["tradeId"], [ScalarFieldType.String])
        });

        for (int i = 0; i < 500; i++)
        {
            await engine.IngestAsync(new UpsertRowCommand
            {
                CollectionId = "trades",
                Key = $"t{i:D3}",
                Fields = new Dictionary<string, string?> { ["tradeId"] = i.ToString("D3") }
            });
        }

        var socket = new ScriptedWebSocket(
            [
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"sortColumn\":\"tradeId\",\"sortAscending\":true,\"startIndex\":0,\"pageSize\":200,\"sendSnapshot\":true,\"messageFormat\":\"compact\",\"filters\":[]}",
                "{\"type\":\"updateview\",\"subscriptionId\":1,\"startIndex\":0,\"pageSize\":400,\"sortColumn\":\"tradeId\",\"sortAscending\":true,\"filters\":[],\"fields\":[],\"snapshotMode\":\"delta\"}"
            ],
            closeAfterSentCount: 404);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessagesAsync(404);
        socket.Close();
        await handleTask;

        var allMessages = socket.SentMessages.ToArray();

        var snapshotStarts = allMessages
            .Where(static message => message.StartsWith("P|", StringComparison.Ordinal))
            .ToArray();
        Assert.Single(snapshotStarts);
        Assert.Equal("P|1|200|500|1|tradeId", snapshotStarts[0]);

        var snapshotStartIndex = Array.IndexOf(allMessages, snapshotStarts[0]);
        var eosIndex = Array.FindIndex(allMessages, snapshotStartIndex + 1,
            static message => message.StartsWith("EOS|", StringComparison.Ordinal));
        Assert.True(snapshotStartIndex >= 0);
        Assert.True(eosIndex > snapshotStartIndex);

        var updateSnapshotMessages = allMessages[(snapshotStartIndex + 1)..eosIndex];
        var snapshotRows = updateSnapshotMessages
            .Where(static message => message.StartsWith("S|", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(200, snapshotRows.Length);
        Assert.Equal("S|1|200|t200|200", snapshotRows[0]);
        Assert.Equal("S|1|399|t399|399", snapshotRows[^1]);

        var insertFrames = updateSnapshotMessages
            .Where(static message => message.StartsWith("I|", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(insertFrames);

        var eosFrames = allMessages
            .Where(static message => message.StartsWith("EOS|", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, eosFrames.Length);
    }

    [Fact]
    public async Task HandleConnectionAsync_UpdateViewViewportExpansionSnapshotModeNo_DoesNotEmitSnapshot()
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions { EagerIndexing = false });
        var publisher = new WebSocketOutboundPublisher(NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new ViewEngine(store, publisher, NullLogger<ViewEngine>.Instance, metrics);
        var manager = new WebSocketSessionManager(
            engine,
            store,
            publisher,
            NullLogger<WebSocketSessionManager>.Instance);

        await engine.IngestAsync(new CreateCollectionCommand
        {
            CollectionId = "trades",
            Schema = new CollectionSchema("trades", ["tradeId"], [ScalarFieldType.String])
        });

        for (int i = 0; i < 500; i++)
        {
            await engine.IngestAsync(new UpsertRowCommand
            {
                CollectionId = "trades",
                Key = $"t{i:D3}",
                Fields = new Dictionary<string, string?> { ["tradeId"] = i.ToString("D3") }
            });
        }

        var socket = new ScriptedWebSocket(
            [
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"sortColumn\":\"tradeId\",\"sortAscending\":true,\"startIndex\":0,\"pageSize\":200,\"sendSnapshot\":true,\"messageFormat\":\"compact\",\"filters\":[]}",
                "{\"type\":\"updateview\",\"subscriptionId\":1,\"startIndex\":0,\"pageSize\":400,\"sortColumn\":\"tradeId\",\"sortAscending\":true,\"filters\":[],\"fields\":[],\"snapshotMode\":\"no\"}"
            ],
            closeAfterSentCount: 1);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessagesAsync(1);
        socket.Close();
        await handleTask;

        var updateMessages = socket.SentMessages.SkipWhile(static m => !m.StartsWith("EOS|", StringComparison.Ordinal)).Skip(1).ToArray();
        Assert.Empty(updateMessages);
    }

    [Fact]
    public async Task HandleConnectionAsync_NewSubscribeIgnoresClientAssignedIdAndAllocatesUniqueId()
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions { EagerIndexing = false });
        var publisher = new WebSocketOutboundPublisher(NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new ViewEngine(store, publisher, NullLogger<ViewEngine>.Instance, metrics);
        var manager = new WebSocketSessionManager(
            engine,
            store,
            publisher,
            NullLogger<WebSocketSessionManager>.Instance);

        await engine.IngestAsync(new CreateCollectionCommand
        {
            CollectionId = "trades",
            Schema = new CollectionSchema("trades", ["instrument"], [ScalarFieldType.String])
        });
        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t1",
            Fields = new Dictionary<string, string?> { ["instrument"] = "AAPL" }
        });

        var socket = new ScriptedWebSocket([
            "{\"type\":\"subscribe\",\"subscriptionId\":1,\"collectionId\":\"trades\",\"startIndex\":0,\"pageSize\":50,\"sendSnapshot\":true,\"messageFormat\":\"json\"}",
            "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"startIndex\":0,\"pageSize\":50,\"sendSnapshot\":true,\"messageFormat\":\"json\"}"
        ], closeAfterSentCount: 5);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessagesAsync(5);
        socket.Close();
        await handleTask;

        var acceptedSubscriptionIds = socket.SentMessages
            .Select(static message => JsonDocument.Parse(message).RootElement)
            .Where(static root => root.GetProperty("type").GetString() == "subscriptionAccepted")
            .Select(static root => root.GetProperty("subscriptionId").GetInt32())
            .ToArray();

        Assert.Equal([1, 2], acceptedSubscriptionIds);
    }

    [Fact]
    public async Task HandleConnectionAsync_SetViewportNoNewArea_LiveDeltasNotBlocked()
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions { EagerIndexing = false });
        var publisher = new WebSocketOutboundPublisher(NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new ViewEngine(store, publisher, NullLogger<ViewEngine>.Instance, metrics);
        var manager = new WebSocketSessionManager(
            engine,
            store,
            publisher,
            NullLogger<WebSocketSessionManager>.Instance);

        await engine.IngestAsync(new CreateCollectionCommand
        {
            CollectionId = "trades",
            Schema = new CollectionSchema("trades", ["instrument"],
                [ScalarFieldType.String])
        });
        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t1",
            Fields = new Dictionary<string, string?> { ["instrument"] = "AAPL" }
        });

        // subscribe (pageSize=50), then setViewport to the same range (contained → engine returns snapshotStart+eos)
        // then a live ingest should still produce a rowInsert
        var socket = new ScriptedWebSocket(
            [
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"startIndex\":0,\"pageSize\":50,\"sendSnapshot\":true,\"messageFormat\":\"json\"}",
                "{\"type\":\"setViewport\",\"subscriptionId\":1,\"startIndex\":0,\"pageSize\":50}"
            ],
            closeAfterSentCount: 7); // subscriptionAccepted + snapshotStart + eos (subscribe) + snapshotStart + eos (setViewport) + rowInsert

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);

        // wait for both snapshots to complete (subscribe + setViewport each produce snapshotStart+eos)
        // subscriptionAccepted(1) + snapshotStart(1) + eos(1) + snapshotStart(1) + eos(1) = 5
        await socket.WaitForMessagesAsync(5);

        // ingest a new row → should produce a live rowInsert if buffering is not stuck
        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t2",
            Fields = new Dictionary<string, string?> { ["instrument"] = "MSFT" }
        });

        await socket.WaitForMessageTypeAsync("rowInsert");
        socket.Close();
        await handleTask;

        var rowInserts = socket.SentMessages
            .Select(static m => JsonDocument.Parse(m).RootElement)
            .Where(static el => el.GetProperty("type").GetString() == "rowInsert")
            .ToList();
        Assert.NotEmpty(rowInserts);
    }

    [Fact]
    public async Task HandleConnectionAsync_SetViewportActivatesBufferBeforeDispatch()
    {
        var publisher = new WebSocketOutboundPublisher(NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new BlockingViewEngine();
        var store = new CollectionStore(new ViewEngineMetrics(), new LiveViewEngineOptions { EagerIndexing = false });
        store.TryCreateCollection(new CollectionSchema("trades", ["instrument"], [ScalarFieldType.String]));
        var manager = new WebSocketSessionManager(
            engine,
            store,
            publisher,
            NullLogger<WebSocketSessionManager>.Instance);

        var socket = new ScriptedWebSocket([
            "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"startIndex\":0,\"pageSize\":50,\"sendSnapshot\":true,\"messageFormat\":\"json\"}",
            "{\"type\":\"setViewport\",\"subscriptionId\":1,\"startIndex\":0,\"pageSize\":50,\"messageFormat\":\"json\"}"
        ]);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await engine.WaitForSetViewportAsync();

        Assert.True(ReadSnapshotActive(publisher, 1, 1));

        engine.ReleaseSetViewport();
        socket.Close();
        await handleTask;
    }

    [Fact]
    public async Task HandleConnectionAsync_RejectedUpdateView_SendsNonTerminalUpdateRejected_CancelsStuckSnapshotBuffer_LiveDeltaStillDelivered()
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions
        {
            EagerIndexing = false,
            RequireExplicitCapabilities = true,
            SortingEnabled = false,
            FilteringEnabled = false
        });
        var publisher = new WebSocketOutboundPublisher(NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new ViewEngine(store, publisher, NullLogger<ViewEngine>.Instance, metrics);
        var manager = new WebSocketSessionManager(
            engine,
            store,
            publisher,
            NullLogger<WebSocketSessionManager>.Instance);

        await engine.IngestAsync(new CreateCollectionCommand
        {
            CollectionId = "trades",
            Schema = new CollectionSchema("trades", ["instrument"], [ScalarFieldType.String])
        });
        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t1",
            Fields = new Dictionary<string, string?> { ["instrument"] = "AAPL" }
        });

        // The subscribe succeeds (no sortColumn/filters requested), but the follow-up updateview
        // requests sortColumn while sorting isn't enabled — this must be rejected. Since its default
        // SnapshotMode is Delta (not No), onBeforeProcess already called BeginViewportSnapshot before
        // the capability check runs, so without the fix IsSnapshotActive would be stuck true forever.
        var socket = new ScriptedWebSocket(
            [
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"startIndex\":0,\"pageSize\":50,\"sendSnapshot\":true,\"messageFormat\":\"json\"}",
                "{\"type\":\"updateview\",\"subscriptionId\":1,\"startIndex\":0,\"pageSize\":50,\"sortColumn\":\"instrument\",\"messageFormat\":\"json\"}"
            ],
            closeAfterSentCount: 20);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessageTypeAsync("updateRejected");

        Assert.False(ReadSnapshotActive(publisher, connectionId: 1, subscriptionId: 1));

        // A live mutation after the rejection must still be delivered live, not buffered forever.
        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t2",
            Fields = new Dictionary<string, string?> { ["instrument"] = "MSFT" }
        });

        await socket.WaitForMessageTypeAsync("rowInsert");
        socket.Close();
        await handleTask;

        var messages = socket.SentMessages
            .Select(static m => JsonDocument.Parse(m).RootElement)
            .ToArray();

        // Must use the distinct, non-terminal "updateRejected" type — never "subscriptionRejected",
        // which a compliant client treats as terminal and would desynchronize from this still-alive
        // subscription (see webHostClient.ts's 'rejected' handling).
        var rejected = messages.Single(static m => m.GetProperty("type").GetString() == "updateRejected");
        Assert.Equal(1, rejected.GetProperty("subscriptionId").GetInt32());
        Assert.Equal("sorting_not_enabled", rejected.GetProperty("reason").GetString());
        Assert.DoesNotContain(messages, static m => m.GetProperty("type").GetString() == "subscriptionRejected");

        Assert.Contains(messages, static m => m.GetProperty("type").GetString() == "rowInsert");
    }

    [Fact]
    public async Task HandleConnectionAsync_SubscribeWithUnknownField_SendsInvalidRequestRejection_ConnectionStaysOpen()
    {
        var (engine, store, publisher, manager) = CreateHost();
        await CreateTradesAsync(engine);

        var socket = new ScriptedWebSocket(
            [
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"fields\":[\"nope\"],\"messageFormat\":\"json\"}",
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}"
            ],
            closeAfterSentCount: int.MaxValue);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessageTypeAsync("subscriptionAccepted");
        socket.Close();
        await handleTask;

        var messages = ParseAll(socket);
        var rejected = messages.Single(static m => m.GetProperty("type").GetString() == "subscriptionRejected");
        Assert.Equal(1, rejected.GetProperty("subscriptionId").GetInt32());
        Assert.Equal("invalid_request", rejected.GetProperty("reason").GetString());
        Assert.Contains("Unknown field 'nope'", rejected.GetProperty("message").GetString());

        var accepted = messages.Single(static m => m.GetProperty("type").GetString() == "subscriptionAccepted");
        Assert.Equal(2, accepted.GetProperty("subscriptionId").GetInt32());
        Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.ServerCloseStatus);
    }

    [Fact]
    public async Task HandleConnectionAsync_UpdateViewWithUnknownField_SendsUpdateRejected_SubscriptionStaysLive()
    {
        var (engine, _, _, manager) = CreateHost();
        await CreateTradesAsync(engine);

        var socket = new ScriptedWebSocket(
            [
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}",
                "{\"type\":\"updateview\",\"subscriptionId\":1,\"fields\":[\"nope\"],\"messageFormat\":\"json\"}"
            ],
            closeAfterSentCount: int.MaxValue);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessageTypeAsync("updateRejected");

        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t2",
            Fields = new Dictionary<string, string?> { ["instrument"] = "MSFT" }
        });
        await socket.WaitForMessageTypeAsync("rowInsert");
        socket.Close();
        await handleTask;

        var messages = ParseAll(socket);
        var rejected = messages.Single(static m => m.GetProperty("type").GetString() == "updateRejected");
        Assert.Equal(1, rejected.GetProperty("subscriptionId").GetInt32());
        Assert.Equal("invalid_request", rejected.GetProperty("reason").GetString());
        Assert.DoesNotContain(messages, static m => m.GetProperty("type").GetString() == "subscriptionRejected");
        Assert.Contains(messages, static m => m.GetProperty("type").GetString() == "rowInsert");
    }

    [Fact]
    public async Task HandleConnectionAsync_UpdateViewForSubscriptionEngineNoLongerKnows_SendsTerminalRejection()
    {
        var (engine, _, _, manager) = CreateHost();
        await CreateTradesAsync(engine);

        var socket = new ScriptedWebSocket(
            ["{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}"],
            closeAfterSentCount: int.MaxValue);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessageTypeAsync("eos");

        // The engine drops the subscription behind the session's back.
        await engine.SubscribeAsync(new UnsubscribeCommand { ConnectionId = 1, SubscriptionId = 1 });
        socket.EnqueueInboundMessage(
            "{\"type\":\"updateview\",\"subscriptionId\":1,\"startIndex\":0,\"pageSize\":10,\"messageFormat\":\"json\"}");
        await socket.WaitForMessageTypeAsync("subscriptionRejected");

        socket.EnqueueInboundMessage("{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}");
        await socket.WaitForMessageCountAsync("subscriptionAccepted", 2);
        socket.Close();
        await handleTask;

        var messages = ParseAll(socket);
        var rejected = messages.Single(static m => m.GetProperty("type").GetString() == "subscriptionRejected");
        Assert.Equal(1, rejected.GetProperty("subscriptionId").GetInt32());
        Assert.Equal("subscription_not_found", rejected.GetProperty("reason").GetString());
        Assert.DoesNotContain(messages, static m => m.GetProperty("type").GetString() == "updateRejected");
        Assert.Equal(2, messages.Count(static m => m.GetProperty("type").GetString() == "subscriptionAccepted"));
    }

    [Fact]
    public async Task HandleConnectionAsync_SubscribeWithNullFilterField_SendsInvalidRequestRejection()
    {
        var (engine, _, _, manager) = CreateHost();
        await CreateTradesAsync(engine);
        var socket = new ScriptedWebSocket([
            "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"filters\":[{\"field\":null,\"operator\":\"eq\",\"value\":\"1\"}],\"messageFormat\":\"json\"}"
        ]);

        await manager.HandleConnectionAsync(socket, CancellationToken.None);

        var rejected = ParseAll(socket).Single();
        Assert.Equal("subscriptionRejected", rejected.GetProperty("type").GetString());
        Assert.Equal("invalid_request", rejected.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("[{\"operator\":\"eq\",\"value\":\"1\"}]")]
    [InlineData("[{\"field\":\"\",\"operator\":\"eq\",\"value\":\"1\"}]")]
    public async Task HandleConnectionAsync_SubscribeWithMissingFilterField_SendsInvalidRequestRejection_ConnectionStaysOpen(
        string filters)
    {
        var (engine, _, _, manager) = CreateHost();
        await CreateTradesAsync(engine);
        var socket = new ScriptedWebSocket(
            [
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"filters\":" + filters + ",\"messageFormat\":\"json\"}",
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}"
            ],
            closeAfterSentCount: int.MaxValue);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessageTypeAsync("subscriptionAccepted");
        socket.Close();
        await handleTask;

        var messages = ParseAll(socket);
        var rejected = messages.Single(static m => m.GetProperty("type").GetString() == "subscriptionRejected");
        Assert.Equal(1, rejected.GetProperty("subscriptionId").GetInt32());
        Assert.Equal("invalid_request", rejected.GetProperty("reason").GetString());
        var accepted = messages.Single(static m => m.GetProperty("type").GetString() == "subscriptionAccepted");
        Assert.Equal(2, accepted.GetProperty("subscriptionId").GetInt32());
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("[{\"operator\":\"eq\",\"value\":\"1\"}]")]
    [InlineData("[{\"field\":\"\",\"operator\":\"eq\",\"value\":\"1\"}]")]
    public async Task HandleConnectionAsync_UpdateViewWithMissingFilterField_SendsUpdateRejected_SubscriptionStaysLive(
        string filters)
    {
        var (engine, _, _, manager) = CreateHost();
        await CreateTradesAsync(engine);

        var socket = new ScriptedWebSocket(
            [
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}",
                "{\"type\":\"updateview\",\"subscriptionId\":1,\"filters\":" + filters + ",\"messageFormat\":\"json\"}"
            ],
            closeAfterSentCount: int.MaxValue);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessageTypeAsync("updateRejected");

        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t2",
            Fields = new Dictionary<string, string?> { ["instrument"] = "MSFT" }
        });
        await socket.WaitForMessageTypeAsync("rowInsert");
        socket.Close();
        await handleTask;

        var messages = ParseAll(socket);
        var rejected = messages.Single(static m => m.GetProperty("type").GetString() == "updateRejected");
        Assert.Equal(1, rejected.GetProperty("subscriptionId").GetInt32());
        Assert.Equal("invalid_request", rejected.GetProperty("reason").GetString());
        Assert.DoesNotContain(messages, static m => m.GetProperty("type").GetString() == "subscriptionRejected");
    }

    [Fact]
    public async Task HandleConnectionAsync_NullType_IsIgnored_ConnectionStaysOpen()
    {
        var (_, _, _, manager) = CreateHost();
        var socket = new ScriptedWebSocket([
            "{\"type\":null}",
            "{\"subscriptionId\":1}",
            "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}"
        ]);

        await manager.HandleConnectionAsync(socket, CancellationToken.None);

        var rejected = ParseAll(socket).Single();
        Assert.Equal("subscriptionRejected", rejected.GetProperty("type").GetString());
        Assert.Equal("collection_not_found", rejected.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("subscribe")]
    [InlineData("updateview")]
    public async Task HandleConnectionAsync_EngineThrows_SendsTerminalInternalErrorRejection_ConnectionStaysOpen(
        string failingType)
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions { EagerIndexing = false });
        var publisher = new WebSocketOutboundPublisher(
            NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        // Message 1 always succeeds; message 2 (the second subscribe, or the updateview) throws.
        var engine = failingType == "subscribe"
            ? new ThrowingOnceViewEngine(typeof(SubscribeCommand), occurrence: 2)
            : new ThrowingOnceViewEngine(typeof(UpdateViewCommand), occurrence: 1);
        var manager = new WebSocketSessionManager(
            engine, store, publisher, NullLogger<WebSocketSessionManager>.Instance);

        var socket = new ScriptedWebSocket(
            [
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}",
                $"{{\"type\":\"{failingType}\",\"subscriptionId\":1,\"collectionId\":\"trades\",\"messageFormat\":\"json\"}}",
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}"
            ],
            closeAfterSentCount: int.MaxValue);

        var handleTask = manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessageTypeAsync("subscriptionRejected");
        await socket.WaitForMessageCountAsync("subscriptionAccepted", 2);
        socket.Close();
        await handleTask;

        // The engine rolls back a subscription whose work threw, so even a failed update is terminal.
        var messages = ParseAll(socket);
        var rejected = messages.Single(static m => m.GetProperty("type").GetString() == "subscriptionRejected");
        Assert.Equal("internal_error", rejected.GetProperty("reason").GetString());
        Assert.DoesNotContain(messages, static m => m.GetProperty("type").GetString() == "updateRejected");
        Assert.DoesNotContain("boom", rejected.GetProperty("message").GetString());
        Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.ServerCloseStatus);
    }

    [Fact]
    public async Task HandleConnectionAsync_FragmentedMessage_IsAssembledBeforeParsing()
    {
        var (_, _, _, manager) = CreateHost();
        var socket = new ScriptedWebSocket([]);
        socket.EnqueueInboundFragments(
            "{\"type\":\"subsc",
            "ribe\",\"collectionId\":\"tra",
            "des\",\"messageFormat\":\"json\"}");

        await manager.HandleConnectionAsync(socket, CancellationToken.None);

        var rejected = ParseAll(socket).Single();
        Assert.Equal("subscriptionRejected", rejected.GetProperty("type").GetString());
        Assert.Contains("trades", rejected.GetProperty("message").GetString());
    }

    [Fact]
    public async Task HandleConnectionAsync_MessageLargerThanReceiveBuffer_IsAssembledBeforeParsing()
    {
        var (_, _, _, manager) = CreateHost();
        var padding = new string('x', 40_000);
        var socket = new ScriptedWebSocket([
            $"{{\"type\":\"subscribe\",\"padding\":\"{padding}\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}}"
        ]);

        await manager.HandleConnectionAsync(socket, CancellationToken.None);

        var rejected = ParseAll(socket).Single();
        Assert.Equal("subscriptionRejected", rejected.GetProperty("type").GetString());
        Assert.Contains("trades", rejected.GetProperty("message").GetString());
    }

    [Fact]
    public async Task HandleConnectionAsync_MessageOverConfiguredMaximum_ClosesWithMessageTooBig()
    {
        var (_, _, _, manager) = CreateHost(new WebSocketInboundOptions { MaxMessageBytes = 1024 });
        var padding = new string('x', 2048);
        var socket = new ScriptedWebSocket([
            $"{{\"type\":\"subscribe\",\"padding\":\"{padding}\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}}",
            "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}"
        ]);

        await manager.HandleConnectionAsync(socket, CancellationToken.None);

        Assert.Equal(WebSocketCloseStatus.MessageTooBig, socket.ServerCloseStatus);
        Assert.Empty(socket.SentMessages);
    }

    [Fact]
    public async Task HandleConnectionAsync_MessageOverConfiguredMaximum_WithQueuedFrames_DrainsThenClosesWithoutAbort()
    {
        var (engine, _, _, manager) = CreateHost(new WebSocketInboundOptions { MaxMessageBytes = 1024 });
        await CreateTradesAsync(engine);
        var padding = new string('x', 2048);
        var socket = new ScriptedWebSocket(
            [
                "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}",
                $"{{\"type\":\"subscribe\",\"padding\":\"{padding}\",\"collectionId\":\"trades\",\"messageFormat\":\"json\"}}"
            ],
            closeAfterSentCount: int.MaxValue) { SendDelay = TimeSpan.FromMilliseconds(50) };

        await manager.HandleConnectionAsync(socket, CancellationToken.None);

        // The close is itself a send: it must wait for the frames already queued, not race them, and the drain
        // must not mistake the intentional close for a dead socket and abort it.
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, socket.ServerCloseStatus);
        Assert.False(socket.ClosedDuringSend);
        Assert.False(socket.WasAborted);
        Assert.Contains(ParseAll(socket), static m => m.GetProperty("type").GetString() == "eos");
    }

    private static (ViewEngine Engine, CollectionStore Store, WebSocketOutboundPublisher Publisher,
        WebSocketSessionManager Manager) CreateHost(WebSocketInboundOptions? inboundOptions = null)
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions { EagerIndexing = false });
        var publisher = new WebSocketOutboundPublisher(
            NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new ViewEngine(store, publisher, NullLogger<ViewEngine>.Instance, metrics);
        var manager = new WebSocketSessionManager(
            engine, store, publisher, NullLogger<WebSocketSessionManager>.Instance, inboundOptions);
        return (engine, store, publisher, manager);
    }

    private static async Task CreateTradesAsync(ViewEngine engine)
    {
        await engine.IngestAsync(new CreateCollectionCommand
        {
            CollectionId = "trades",
            Schema = new CollectionSchema("trades", ["instrument"], [ScalarFieldType.String])
        });
        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t1",
            Fields = new Dictionary<string, string?> { ["instrument"] = "AAPL" }
        });
    }

    private static JsonElement[] ParseAll(ScriptedWebSocket socket) =>
        socket.SentMessages.Select(static m => JsonDocument.Parse(m).RootElement).ToArray();

    private sealed class ThrowingOnceViewEngine(Type failOn, int occurrence) : IViewEngine
    {
        private int _seen;

        public Task<IReadOnlyList<ViewDelta>> SubscribeAsync(SubscriptionCommand command, CancellationToken ct = default)
        {
            if (command.GetType() == failOn && Interlocked.Increment(ref _seen) == occurrence)
            {
                throw new InvalidOperationException("boom");
            }

            return Task.FromResult<IReadOnlyList<ViewDelta>>([]);
        }

        public Task<IReadOnlyList<ViewDelta>> SubscribeAsync(
            SubscriptionCommand command, Action? onBeforeProcess, CancellationToken ct = default)
        {
            onBeforeProcess?.Invoke();
            return SubscribeAsync(command, ct);
        }

        public Task<IngestResult> IngestAsync(IngestCommand command, CancellationToken ct = default) =>
            Task.FromResult(IngestResult.Ok());
    }

    private static bool ReadSnapshotActive(WebSocketOutboundPublisher publisher, int connectionId, int subscriptionId)
    {
        var connectionsField = typeof(WebSocketOutboundPublisher)
            .GetField("_connections", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var connections = (System.Collections.IDictionary?)connectionsField?.GetValue(publisher);
        var connection = connections?[connectionId];
        var subscriptionsProperty = connection?.GetType().GetProperty("Subscriptions");
        var subscriptions = (System.Collections.IDictionary?)subscriptionsProperty?.GetValue(connection);
        var subscription = subscriptions?[subscriptionId];
        var isSnapshotActiveProperty = subscription?.GetType().GetProperty("IsSnapshotActive");
        return isSnapshotActiveProperty is not null && (bool)isSnapshotActiveProperty.GetValue(subscription)!;
    }

    private sealed class BlockingViewEngine : IViewEngine
    {
        private readonly TaskCompletionSource _setViewportStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _setViewportRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<ViewDelta>> SubscribeAsync(SubscriptionCommand command, CancellationToken ct = default)
        {
            if (command is UpdateViewCommand)
            {
                _setViewportStarted.TrySetResult();
                await _setViewportRelease.Task.WaitAsync(ct);
                return [];
            }

            return [];
        }

        public Task<IReadOnlyList<ViewDelta>> SubscribeAsync(SubscriptionCommand command, Action? onBeforeProcess, CancellationToken ct = default)
        {
            onBeforeProcess?.Invoke();
            return SubscribeAsync(command, ct);
        }

        public Task<IngestResult> IngestAsync(IngestCommand command, CancellationToken ct = default) =>
            Task.FromResult(IngestResult.Ok());

        public Task WaitForSetViewportAsync() => _setViewportStarted.Task;

        public void ReleaseSetViewport() => _setViewportRelease.TrySetResult();
    }

    [Fact]
    public async Task HandleConnectionAsync_SubscribeWithFieldPresetId_AppliesFilterPresetFilter()
    {
        var metrics = new ViewEngineMetrics();
        var store = new CollectionStore(metrics, new LiveViewEngineOptions { EagerIndexing = false });
        var publisher = new WebSocketOutboundPublisher(NullLogger<WebSocketOutboundPublisher>.Instance, new WebSocketOutboundOptions());
        var engine = new ViewEngine(store, publisher, NullLogger<ViewEngine>.Instance, metrics);
        var manager = new WebSocketSessionManager(
            engine,
            store,
            publisher,
            NullLogger<WebSocketSessionManager>.Instance);

        await engine.IngestAsync(new CreateCollectionCommand
        {
            CollectionId = "trades",
            Schema = new CollectionSchema("trades", ["instrument", "status", "amount", "valueDate"],
                [ScalarFieldType.String, ScalarFieldType.String, ScalarFieldType.Decimal, ScalarFieldType.DateOnly])
        });
        await engine.IngestAsync(new CreateFilterPresetCommand
        {
            CollectionId = "trades",
            FilterPresetId = "today",
            Filters = [new FilterSpec("valueDate", FilterOperator.Eq, "2024-01-15")]
        });
        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t1",
            Fields = new Dictionary<string, string?>
            {
                ["instrument"] = "AAPL",
                ["status"] = "open",
                ["amount"] = "1000",
                ["valueDate"] = "2024-01-15"
            }
        });
        await engine.IngestAsync(new UpsertRowCommand
        {
            CollectionId = "trades",
            Key = "t2",
            Fields = new Dictionary<string, string?>
            {
                ["instrument"] = "MSFT",
                ["status"] = "open",
                ["amount"] = "2000",
                ["valueDate"] = "2024-01-16"
            }
        });

        var socket = new ScriptedWebSocket([
            "{\"type\":\"subscribe\",\"collectionId\":\"trades\",\"fieldPresetId\":\"today\",\"startIndex\":0,\"pageSize\":50,\"sendSnapshot\":true,\"messageFormat\":\"json\"}"
        ]);

        await manager.HandleConnectionAsync(socket, CancellationToken.None);
        await socket.WaitForMessagesAsync(1);

        var accepted = socket.SentMessages
            .Select(static message => JsonDocument.Parse(message))
            .Select(static document => document.RootElement)
            .First(static root => root.GetProperty("type").GetString() == "subscriptionAccepted");

        Assert.Equal(1, accepted.GetProperty("totalCount").GetInt32());
    }

    private sealed class ScriptedWebSocket : WebSocket
    {
        private readonly Queue<(byte[] Data, bool EndOfMessage)> _inboundFrames = new();
        private readonly object _inboundLock = new();
        private readonly List<string> _sentMessages = [];
        private readonly int _closeAfterSentCount;
        private WebSocketState _state = WebSocketState.Open;
        private byte[]? _currentFrame;
        private bool _currentFrameEndsMessage;
        private int _currentFrameOffset;

        public ScriptedWebSocket(IEnumerable<string> inboundMessages, int closeAfterSentCount = 1)
        {
            foreach (var message in inboundMessages)
            {
                _inboundFrames.Enqueue((Encoding.UTF8.GetBytes(message), true));
            }

            _closeAfterSentCount = closeAfterSentCount;
        }

        public WebSocketCloseStatus? ServerCloseStatus { get; private set; }

        // Slows each outbound send so a test can catch the server closing or aborting while a send is in flight.
        public TimeSpan SendDelay { get; init; }
        public bool WasAborted { get; private set; }
        public bool ClosedDuringSend { get; private set; }
        private int _sendsInFlight;

        // Allows tests to feed additional inbound messages after the connection has already
        // started processing, e.g. to simulate a client resubscribing once server-side state changes.
        public void EnqueueInboundMessage(string message)
        {
            EnqueueInboundFragments(message);
        }

        // Each fragment is delivered as its own frame; only the last one carries EndOfMessage.
        public void EnqueueInboundFragments(params string[] fragments)
        {
            lock (_inboundLock)
            {
                for (var i = 0; i < fragments.Length; i++)
                {
                    _inboundFrames.Enqueue((Encoding.UTF8.GetBytes(fragments[i]), i == fragments.Length - 1));
                }
            }
        }

        public IReadOnlyList<string> SentMessages
        {
            get
            {
                lock (_sentMessages)
                {
                    return _sentMessages.ToArray();
                }
            }
        }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public void Close() => _state = WebSocketState.CloseReceived;

        public async Task WaitForMessagesAsync(int expectedCount)
        {
            var timeoutAt = DateTime.UtcNow.AddSeconds(5);
            while (SentMessages.Count < expectedCount && DateTime.UtcNow < timeoutAt)
            {
                await Task.Delay(25);
            }
        }

        public async Task WaitForMessageTypeAsync(string type)
        {
            var timeoutAt = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < timeoutAt)
            {
                if (SentMessages.Any(m =>
                {
                    try { return JsonDocument.Parse(m).RootElement.GetProperty("type").GetString() == type; }
                    catch { return false; }
                }))
                {
                    return;
                }

                await Task.Delay(25);
            }
        }

        public async Task WaitForMessageCountAsync(string type, int count)
        {
            var timeoutAt = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < timeoutAt)
            {
                if (SentMessages.Count(m =>
                    {
                        try { return JsonDocument.Parse(m).RootElement.GetProperty("type").GetString() == type; }
                        catch { return false; }
                    }) >= count)
                {
                    return;
                }

                await Task.Delay(25);
            }
        }

        public override void Abort()
        {
            WasAborted = true;
            _state = WebSocketState.Aborted;
        }

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            ClosedDuringSend |= Volatile.Read(ref _sendsInFlight) > 0;
            ServerCloseStatus ??= closeStatus;
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            ClosedDuringSend |= Volatile.Read(ref _sendsInFlight) > 0;
            ServerCloseStatus ??= closeStatus;
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose()
        {
            _state = WebSocketState.Closed;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer,
            CancellationToken cancellationToken)
        {
            var timeoutAt = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                lock (_inboundLock)
                {
                    if (_currentFrame is null && _inboundFrames.Count > 0)
                    {
                        (_currentFrame, _currentFrameEndsMessage) = _inboundFrames.Dequeue();
                        _currentFrameOffset = 0;
                    }

                    if (_currentFrame is not null)
                    {
                        // Like a real socket, a frame larger than the caller's buffer arrives in pieces.
                        var count = Math.Min(buffer.Count, _currentFrame.Length - _currentFrameOffset);
                        Array.Copy(_currentFrame, _currentFrameOffset, buffer.Array!, buffer.Offset, count);
                        _currentFrameOffset += count;
                        var frameDone = _currentFrameOffset == _currentFrame.Length;
                        var endOfMessage = frameDone && _currentFrameEndsMessage;
                        if (frameDone)
                        {
                            _currentFrame = null;
                        }

                        return new WebSocketReceiveResult(count, WebSocketMessageType.Text, endOfMessage);
                    }
                }

                if (_state == WebSocketState.CloseReceived ||
                    SentMessages.Count >= _closeAfterSentCount ||
                    DateTime.UtcNow >= timeoutAt)
                {
                    _state = WebSocketState.CloseReceived;
                    return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
                }

                await Task.Delay(10, cancellationToken);
            }
        }

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public override async Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sendsInFlight);
            try
            {
                if (SendDelay > TimeSpan.Zero)
                {
                    await Task.Delay(SendDelay, cancellationToken);
                }

                if (messageType == WebSocketMessageType.Text)
                {
                    lock (_sentMessages)
                    {
                        _sentMessages.Add(Encoding.UTF8.GetString(buffer));
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _sendsInFlight);
            }
        }

        public override ValueTask SendAsync(
            ReadOnlyMemory<byte> buffer,
            WebSocketMessageType messageType,
            WebSocketMessageFlags endOfMessage,
            CancellationToken cancellationToken)
        {
            if (messageType == WebSocketMessageType.Text)
            {
                lock (_sentMessages)
                {
                    _sentMessages.Add(Encoding.UTF8.GetString(buffer.Span));
                }
            }

            return ValueTask.CompletedTask;
        }
    }
}
