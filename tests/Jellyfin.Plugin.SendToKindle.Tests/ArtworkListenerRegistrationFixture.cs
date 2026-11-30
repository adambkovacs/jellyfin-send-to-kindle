using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Api.WebSocketListeners;

// The host discovers this implementation by Jellyfin's actual type name before replacing its descriptor.
public sealed class SessionInfoWebSocketListener : IWebSocketListener
{
    public Task ProcessMessageAsync(WebSocketMessageInfo message) => throw new NotSupportedException();
    public Task ProcessWebSocketConnectedAsync(IWebSocketConnection connection, HttpContext httpContext) => throw new NotSupportedException();
}
