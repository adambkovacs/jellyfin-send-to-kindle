using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SendToKindle.Artwork;
using Jellyfin.Plugin.SendToKindle.LibraryManagement;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SendToKindle.Controllers;

// Separate from the household management controller: the indexer uses Jellyfin's
// native elevated service credential, not a household capability or delivery token.
[ApiController]
[Route("BooksManagement")]
// AuthenticationMiddleware still validates the native header. Enforce elevation
// below against live records so even denials use this endpoint's private JSON policy.
[AllowAnonymous]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BooksIndexStateController(ILibraryManager library, ArtworkSessions sessions,
    IAuthenticationManager keys) : ControllerBase
{
    [HttpGet("{bookId}/IndexState")]
    public async Task<IActionResult> GetIndexState([FromRoute] string bookId)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (Request.Query.Count != 0) return Reply(new { error = "invalid_request" }, 400);
        if (!ArtworkRequestAuthority.HasHeader(Request) || User.Identity?.IsAuthenticated != true
            || !bool.TryParse(User.FindFirst("Jellyfin-IsApiKey")?.Value, out bool isApiKey))
            return Reply(new { error = "unauthorized" }, 401);

        Jellyfin.Database.Implementations.Entities.User? user = null;
        if (isApiKey)
        {
            if (!await ArtworkRequestAuthority.HasLiveApiKeyAsync(HttpContext, keys).ConfigureAwait(false))
                return Reply(new { error = "unauthorized" }, 401);
        }
        else
        {
            user = sessions.CurrentUser(HttpContext);
            if (user is null) return Reply(new { error = "unauthorized" }, 401);
            if (!user.HasPermission(PermissionKind.IsAdministrator)) return Reply(new { error = "forbidden" }, 403);
        }

        if (!LibraryOperationsWire.TryBookId(bookId, out Guid id)
            || library.GetItemById<Book>(id, user) is null
            || library.RetrieveItem(id) is not Book { IsVirtualItem: false, Path: { Length: > 0 } path } book
            || !Path.IsPathFullyQualified(path))
            return Reply(new { error = "unavailable" }, 404);

        // RetrieveItem reads committed state. The in-flight refresh can advance the
        // object's timestamp before metadata saving and the database commit.
        return Reply(new IndexState(book.Id.ToString("N"), book.DateLastRefreshed.Ticks), 200);
    }

    internal sealed record IndexState(string BookId, long RefreshTicks);
    private static JsonResult Reply<T>(T value, int status) => new(value, LibraryOperationsWire.Json) { StatusCode = status };
}
