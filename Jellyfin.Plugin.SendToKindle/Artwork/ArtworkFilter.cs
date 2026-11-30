using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SendToKindle.Artwork;

public sealed class ArtworkFilter(ILibraryManager library, ArtworkRequestAuthority authority, ILogger<ArtworkFilter> logger) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (!(HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
            || context.ActionDescriptor is not ControllerActionDescriptor action)
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Operate on Jellyfin's matched MVC action and decoded route values. This covers route aliases,
        // base URLs and legacy/HEAD routes without duplicating ASP.NET path parsing or matching query IDs.
        var values = context.RouteData.Values;
        bool itemRoute = action.ControllerName == "Image" && values.ContainsKey("itemId");
        bool personRoute = action.ControllerName == "Image" && action.ActionName.StartsWith("GetPersonImage", StringComparison.Ordinal)
            || action.ControllerName == "Persons" && action.ActionName == "GetPerson";
        bool detail = action.ControllerName == "UserLibrary" && action.ActionName is "GetItem" or "GetItemLegacy";
        bool apiKey = ArtworkRequestAuthority.IsApiKey(http);
        bool apiKeyCatalog = apiKey && ArtworkRequestAuthority.IsCatalogRead(http.Request, action);
        if (!(apiKeyCatalog || itemRoute || personRoute || detail))
        {
            await next().ConfigureAwait(false);
            return;
        }

        try
        {
            ArtworkViewer? catalogViewer = null;
            if (apiKeyCatalog)
            {
                ProtectResponse(http);
                catalogViewer = await authority.GetApiKeyViewerAsync(http, context.RouteData).ConfigureAwait(false);
                if (catalogViewer is null)
                {
                    context.Result = new StatusCodeResult(StatusCodes.Status401Unauthorized);
                    return;
                }

                if (!ArtworkRequestAuthority.PrepareCatalogRead(http, action, catalogViewer))
                {
                    context.Result = new BadRequestResult();
                    return;
                }
            }

            BaseItem? item = personRoute ? library.GetPerson(values["name"]?.ToString() ?? string.Empty)
                : Guid.TryParse(values["itemId"]?.ToString(), out var id) && id != Guid.Empty ? library.GetItemById(id) : null;
            bool privateBookDetail = apiKeyCatalog && item?.GetBaseItemKind() is BaseItemKind.Book or BaseItemKind.AudioBook;
            if (item is not null && catalogViewer?.User is { } actor && library.GetItemById<BaseItem>(item.Id, actor) is null)
            {
                context.Result = new NotFoundResult();
                return;
            }

            var target = (itemRoute || personRoute || privateBookDetail || detail && item is Person)
                ? ArtworkTarget.Resolve(library, item) : null;
            if (target is not null && target.Scope != ArtworkScope.Public)
            {
                if (!apiKeyCatalog) ProtectResponse(http);
                bool primaryImage = action.ControllerName == "Image"
                    && Enum.TryParse(values["imageType"]?.ToString(), ignoreCase: true, out ImageType imageType)
                    && imageType == ImageType.Primary;
                var viewer = catalogViewer ?? (apiKey && primaryImage
                    ? await authority.GetApiKeyViewerAsync(http, context.RouteData).ConfigureAwait(false)
                    : await authority.GetUserViewerAsync(http, allowCookie: true).ConfigureAwait(false));
                if (viewer is null)
                {
                    context.Result = new StatusCodeResult(StatusCodes.Status401Unauthorized);
                    return;
                }

                if (!viewer.CanSee(library, target))
                {
                    context.Result = new NotFoundResult();
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never log request URLs, headers, image filenames or provider exception messages.
            logger.LogWarning("Artwork authorization failed during a {FailureType} operation", ex.GetType().Name);
            ProtectResponse(http);
            context.Result = new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
            return;
        }

        await next().ConfigureAwait(false);
    }

    internal static void ProtectResponse(HttpContext http)
    {
        static void NoStore(IHeaderDictionary headers)
        {
            headers.CacheControl = "private, no-store";
            headers.Pragma = "no-cache";
            headers.Remove("Cache-Status");
            headers.Remove("Surrogate-Control");
            headers.Remove("Age");
            headers.Remove("ETag");
            headers.Remove("Expires");
            headers.Remove("Last-Modified");
        }

        NoStore(http.Response.Headers);
        http.Response.OnStarting(() => { NoStore(http.Response.Headers); return Task.CompletedTask; });
        http.Request.Headers.CacheControl = "no-cache";
        http.Request.Headers.Remove("If-None-Match");
        http.Request.Headers.Remove("If-Modified-Since");
    }
}
