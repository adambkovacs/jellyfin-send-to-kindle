using Jellyfin.Plugin.SendToKindle.Artwork;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SendToKindle.Controllers;

[ApiController]
[Route("BooksArtwork/Session")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ArtworkSessionController(ArtworkSessions sessions) : ControllerBase
{
    internal static bool SameOrigin(HttpRequest request, string? configured) =>
        Uri.TryCreate(configured, UriKind.Absolute, out var origin) && origin.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(origin.UserInfo) && origin.PathAndQuery == "/" && string.IsNullOrEmpty(origin.Fragment)
        && request.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
        && string.Equals(request.Headers.Origin.ToString(), origin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
        && string.Equals(request.Scheme + "://" + request.Host.ToUriComponent(), origin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

    private static CookieOptions Cookie() => new() { Path = "/", HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax };
    private bool OriginAllowed() => SameOrigin(Request, Environment.GetEnvironmentVariable("BOOKS_ARTWORK_ORIGIN"));

    [HttpPost]
    [Authorize]
    public IActionResult Exchange()
    {
        if (!ArtworkRegistration.Enabled) return NotFound();
        if (!OriginAllowed()) return StatusCode(StatusCodes.Status403Forbidden);
        if (sessions.HeaderSession(HttpContext) is not { } device || sessions.CurrentUser(HttpContext) is null) return Unauthorized();
        string handle = sessions.Issue(device, Request.Cookies[ArtworkSessions.CookieName]);
        var options = Cookie();
        options.MaxAge = ArtworkSessions.Lifetime;
        Response.Cookies.Append(ArtworkSessions.CookieName, handle, options);
        return NoContent();
    }

    [HttpDelete]
    [AllowAnonymous]
    public IActionResult Forget()
    {
        if (!ArtworkRegistration.Enabled) return NotFound();
        if (!OriginAllowed()) return StatusCode(StatusCodes.Status403Forbidden);
        sessions.Revoke(Request.Cookies[ArtworkSessions.CookieName]);
        Response.Cookies.Delete(ArtworkSessions.CookieName, Cookie());
        return NoContent();
    }
}
