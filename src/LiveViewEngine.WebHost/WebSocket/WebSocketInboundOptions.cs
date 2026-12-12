namespace ViewEngineServer.WebApp.WebSocket;

public sealed class WebSocketInboundOptions
{
    // Largest client message, after its frames are assembled, before the connection is closed with
    // MessageTooBig. Client messages are small JSON commands, so this only bounds per-connection memory.
    public int MaxMessageBytes { get; init; } = 64 * 1024;
}
