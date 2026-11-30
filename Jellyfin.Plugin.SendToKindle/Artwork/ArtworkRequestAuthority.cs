using System.Globalization;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;

namespace Jellyfin.Plugin.SendToKindle.Artwork;

public sealed class ArtworkRequestAuthority(ArtworkSessions sessions, IAuthenticationManager keys,
    IAuthorizationService authorization, IAuthorizationPolicyProvider policies)
{
    private static readonly object CatalogKey = new();
    private static readonly string[] ScopeNames = ["userId", "actorUserId", "booksArtworkUser"];

    internal static bool HasHeader(HttpRequest request) =>
        request.Headers.ContainsKey("Authorization") || request.Headers.ContainsKey("X-Emby-Authorization")
        || request.Headers.ContainsKey("X-Emby-Token") || request.Headers.ContainsKey("X-MediaBrowser-Token");

    internal static bool IsApiKey(HttpContext http) =>
        bool.TryParse(http.User.FindFirst("Jellyfin-IsApiKey")?.Value, out bool apiKey) && apiKey;

    internal static async Task<bool> HasLiveApiKeyAsync(HttpContext http, IAuthenticationManager keys)
    {
        // Jellyfin validates the native credentials and identifies the API-key principal.
        // Recheck the live key record and exclude native query-token fallback.
        return HasHeader(http.Request) && !ArtworkSessions.HasQueryCredential(http.Request)
            && http.User.Identity?.IsAuthenticated == true && IsApiKey(http)
            && http.User.FindFirst("Jellyfin-Token")?.Value is { Length: > 0 } token
            && (await keys.GetApiKeys().ConfigureAwait(false)).Any(key => key.AccessToken == token);
    }

    internal static bool IsCatalogRead(HttpRequest request, ActionDescriptor action) =>
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        && (IsCatalogList(action) || action is ControllerActionDescriptor
        {
            ControllerName: "UserLibrary", ActionName: "GetItem" or "GetItemLegacy"
        } or ControllerActionDescriptor
        {
            ControllerName: "Persons", ActionName: "GetPerson"
        });

    private static bool IsCatalogList(ActionDescriptor action) => action is ControllerActionDescriptor
    {
        ControllerName: "Items", ActionName: "GetItems" or "GetItemsByUserIdLegacy"
    } or ControllerActionDescriptor
    {
        ControllerName: "Persons", ActionName: "GetPersons"
    };

    internal static CatalogAuthority? GetCatalogAuthority(HttpContext http) =>
        http.Items.TryGetValue(CatalogKey, out var value) ? (CatalogAuthority?)value : null;

    internal static bool PrepareCatalogRead(HttpContext http, ActionDescriptor action, ArtworkViewer viewer)
    {
        var originalQuery = http.Request.Query;
        ScopedCatalogPage? page = null;
        if (viewer.User is { } user)
        {
            // Native model binding consumes userId. Treat validated aliases as the same actor before
            // Jellyfin builds the query, and retain the original filters for the author index.
            var query = new Dictionary<string, StringValues>(originalQuery, StringComparer.OrdinalIgnoreCase)
            {
                ["userId"] = user.Id.ToString("N")
            };
            if (IsCatalogList(action))
            {
                if (!ScopedCatalogPage.TryRead(originalQuery, out page)) return false;
                // Persons has no count toggle and uses zero as its unlimited limit;
                // Items uses an explicit zero limit for a count-only response.
                if (action is ControllerActionDescriptor { ControllerName: "Persons" } && page is not null)
                    page = page with { Limit = page.Limit == 0 ? null : page.Limit, ReportTotal = true };

                // Native item queries can include rows without standalone access. Get a complete
                // bounded candidate set so authorization runs before returning any count or page.
                query["startIndex"] = "0";
                query["limit"] = (ScopedCatalogPage.MaxCandidates + 1).ToString(CultureInfo.InvariantCulture);
                query["enableTotalRecordCount"] = "true";
            }

            http.Request.Query = new QueryCollection(query);
        }

        http.Items[CatalogKey] = new CatalogAuthority(viewer, originalQuery, page);
        return true;
    }

    internal async Task<ArtworkViewer?> GetApiKeyViewerAsync(HttpContext http, RouteData route)
    {
        if (!TryReadScope(http.Request.Query, route, out Guid scope)
            || !await HasLiveApiKeyAsync(http, keys).ConfigureAwait(false)) return null;
        if (scope == Guid.Empty) return new ArtworkViewer(null, IsApiKey: true);
        var user = sessions.GetActiveUser(scope);
        return user is not null && await ArtworkSessions.ApplyUserPolicyAsync(http, user, authorization, policies).ConfigureAwait(false)
            ? new ArtworkViewer(user, IsApiKey: true) : null;
    }

    internal async Task<ArtworkViewer?> GetUserViewerAsync(HttpContext http, bool allowCookie)
    {
        if (!allowCookie && !HasHeader(http.Request)) return null;
        var user = sessions.CurrentUser(http);
        var requested = http.Request.Query["booksArtworkUser"];
        if (user is null || allowCookie && requested.Count > 0
            && (requested.Count != 1 || !Guid.TryParse(requested[0], out var id) || id != user.Id)) return null;
        return await ArtworkSessions.ApplyUserPolicyAsync(http, user, authorization, policies).ConfigureAwait(false)
            ? new ArtworkViewer(user) : null;
    }

    private static bool TryReadScope(IQueryCollection query, RouteData route, out Guid scope)
    {
        Guid found = Guid.Empty;
        bool Include(string? raw)
        {
            if (!Guid.TryParse(raw, out var id) || id == Guid.Empty || (found != Guid.Empty && id != found)) return false;
            found = id;
            return true;
        }

        scope = Guid.Empty;
        foreach (string name in ScopeNames)
        {
            if (route.Values.TryGetValue(name, out var routeValue) && !Include(routeValue?.ToString())) return false;
            if (query.TryGetValue(name, out var queryValues) && (queryValues.Count != 1 || !Include(queryValues[0]))) return false;
        }

        scope = found;
        return true;
    }
}

internal sealed record ArtworkViewer(User? User, bool IsApiKey = false)
{
    internal bool CanSee(ILibraryManager library, ArtworkTarget target) =>
        (!IsApiKey || target.Scope is ArtworkScope.Book or ArtworkScope.Person)
        && (User is { } user ? target.Visible(library, user) : IsApiKey);
}

internal sealed record CatalogAuthority(ArtworkViewer Viewer, IQueryCollection OriginalQuery, ScopedCatalogPage? Page);

internal sealed record ScopedCatalogPage(int StartIndex, int? Limit, bool ReportTotal)
{
    internal const int MaxCandidates = 4096;

    internal static bool TryRead(IQueryCollection query, out ScopedCatalogPage? page)
    {
        page = null;
        if (!ReadNumber("startIndex", out var start) || !ReadNumber("limit", out var limit)) return false;
        bool reportTotal = true;
        if (query.TryGetValue("enableTotalRecordCount", out var count)
            && (count.Count != 1 || !bool.TryParse(count[0], out reportTotal))) return false;
        page = new ScopedCatalogPage(start ?? 0, limit, reportTotal);
        return true;

        bool ReadNumber(string name, out int? number)
        {
            number = null;
            if (!query.TryGetValue(name, out var values)) return true;
            if (values.Count != 1 || !int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                || parsed < 0) return false;
            number = parsed;
            return true;
        }
    }
}
