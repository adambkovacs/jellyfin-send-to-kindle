using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SendToKindle.Artwork;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Jellyfin.Plugin.SendToKindle.Authors;

internal sealed class BookAuthorViewer(ILibraryManager library, User? user)
{
    private readonly Dictionary<string, bool> _visiblePeople = new(StringComparer.OrdinalIgnoreCase);
    internal User? User { get; } = user;

    internal static BookAuthorViewer? Resolve(ILibraryManager library, IUserManager? users, HttpContext http, RouteData route,
        ArtworkViewer? apiKeyViewer)
    {
        var principal = http.User;
        if (principal.Identity?.IsAuthenticated != true) return null;

        if (ArtworkRequestAuthority.IsApiKey(http))
            return apiKeyViewer is null ? null : new BookAuthorViewer(library, apiKeyViewer.User);

        bool administrator = principal.IsInRole("Administrator");
        if (!Guid.TryParse(principal.FindFirstValue("Jellyfin-UserId"), out var callerId) || callerId == Guid.Empty) return null;

        string? userId = route.Values.TryGetValue("userId", out var routeId) ? routeId?.ToString() : http.Request.Query["userId"].FirstOrDefault();
        Guid requestedId = Guid.Empty;
        if (!string.IsNullOrWhiteSpace(userId) && !Guid.TryParse(userId, out requestedId)) return null;
        if (requestedId != Guid.Empty && requestedId != callerId && !administrator) return null;

        var effectiveId = requestedId == Guid.Empty ? callerId : requestedId;
        var effective = users?.GetUserById(effectiveId);
        return effective is not null && !effective.HasPermission(PermissionKind.IsDisabled) && effective.IsParentalScheduleAllowed()
            ? new BookAuthorViewer(library, effective) : null;
    }

    internal bool CanSeeCredit(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (User is null) return true;
        if (_visiblePeople.TryGetValue(name, out bool visible)) return visible;
        // GetPerson resolves Jellyfin's normalized path ID, so a credited spelling such
        // as "Sam Jr." is still governed by visibility on the shared "Sam Jr" Person.
        visible = library.GetPerson(name)?.IsVisible(User) ?? true;
        _visiblePeople.Add(name, visible);
        return visible;
    }
}
