using System.Collections.Concurrent;
using System.Net.WebSockets;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;

namespace JellyfinMod.Services.Import;

/// <summary>
/// Every open websocket connection to Jellyfin and the user who signed it in, for <see cref="QueuePush"/> (Astra review of the
/// staging preview, findings 1 and 6). Jellyfin's own session messages go to a session's single most recently active socket, so a
/// second tab on the same device missed every push, and to every session that merely lists a user as an additional user, so an
/// administrator's queue reached a restricted account's TV. Jellyfin hands each new connection to every registered
/// <see cref="IWebSocketListener"/>; this one only notes it, by the user its own token authenticated, and forgets it when it closes.
/// </summary>
public sealed class QueueSockets : IWebSocketListener
{
    private readonly ConcurrentDictionary<IWebSocketConnection, Guid> _open = new(ReferenceEqualityComparer.Instance);

    /// <summary>Raised when a signed-in connection opens.</summary>
    public event Action? Opened;

    /// <summary>Gets each open connection with the user its token signed in; connections without a user are left out.</summary>
    public IReadOnlyList<(IWebSocketConnection Connection, Guid UserId)> Open()
    {
        // Jellyfin raises Closed only when its receive loop ends normally or loses the connection; one that ended otherwise is
        // dropped here, so nothing is kept for the life of the server.
        foreach (var gone in _open.Keys.Where(connection => connection.State is WebSocketState.Closed or WebSocketState.Aborted).ToArray())
            Forget(gone);
        return _open.Where(pair => pair.Key.State == WebSocketState.Open).Select(pair => (pair.Key, pair.Value)).ToArray();
    }

    /// <inheritdoc />
    public Task ProcessMessageAsync(WebSocketMessageInfo message) => Task.CompletedTask;

    /// <inheritdoc />
    public Task ProcessWebSocketConnectedAsync(IWebSocketConnection connection, HttpContext httpContext)
    {
        // The token's own user: never a session's additional users, and nothing for an API key without one.
        var userId = connection.AuthorizationInfo?.UserId ?? Guid.Empty;
        if (userId == Guid.Empty) return Task.CompletedTask;
        connection.Closed += OnClosed;
        _open[connection] = userId;
        // A connection that closed before the handler was attached is dropped here; one closing later raises Closed.
        if (connection.State is WebSocketState.Closed or WebSocketState.Aborted) Forget(connection);
        Opened?.Invoke();
        return Task.CompletedTask;
    }

    private void OnClosed(object? sender, EventArgs eventArgs)
    {
        if (sender is IWebSocketConnection connection) Forget(connection);
    }

    private void Forget(IWebSocketConnection connection)
    {
        connection.Closed -= OnClosed;
        _open.TryRemove(connection, out _);
    }
}
