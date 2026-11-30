using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.SendToKindle.Artwork;

public sealed class ArtworkSessions(IDeviceManager devices, IUserManager users) : IDisposable
{
    internal const string CookieName = "__Host-books-artwork";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);
    private readonly MemoryCache _handles = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private sealed record Binding(Guid UserId, string DeviceId, int RowId, byte[] TokenDigest);

    internal static bool HasQueryCredential(HttpRequest request) => request.Query.Keys.Any(key =>
        key.Equals("api_key", StringComparison.OrdinalIgnoreCase) || key.Equals("ApiKey", StringComparison.OrdinalIgnoreCase)
        || key.Equals("access_token", StringComparison.OrdinalIgnoreCase) || key.Equals("token", StringComparison.OrdinalIgnoreCase)
        || key.Equals("X-Emby-Token", StringComparison.OrdinalIgnoreCase) || key.Equals("X-MediaBrowser-Token", StringComparison.OrdinalIgnoreCase));

    // The standard Jellyfin authentication handler already parsed the native header and validated its token.
    // Never accept an API-key principal or let an invalid explicit header fall back to someone else's cookie.
    internal Device? HeaderSession(HttpContext context)
    {
        if (!ArtworkRequestAuthority.HasHeader(context.Request) || HasQueryCredential(context.Request) || context.User.Identity?.IsAuthenticated != true
            || !string.Equals(context.User.FindFirstValue("Jellyfin-IsApiKey"), "False", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(context.User.FindFirstValue("Jellyfin-UserId"), out Guid id) || id == Guid.Empty
            || context.User.FindFirstValue("Jellyfin-Token") is not { Length: > 0 } token) return null;
        return devices.GetDevices(new DeviceQuery { AccessToken = token, UserId = id }).Items.SingleOrDefault();
    }

    private static byte[] Digest(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    internal string Issue(Device device, string? previous)
    {
        // A second tab renewing the same live session may keep the same opaque handle.
        if (previous is not null && _handles.TryGetValue(previous, out Binding? old) && old is not null && Matches(old, device))
        {
            _handles.Set(previous, old, Options());
            return previous;
        }

        Revoke(previous);
        string handle = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _handles.Set(handle, new Binding(device.UserId, device.DeviceId, device.Id, Digest(device.AccessToken)), Options());
        return handle;
    }

    private static MemoryCacheEntryOptions Options() => new MemoryCacheEntryOptions()
        .SetAbsoluteExpiration(Lifetime).SetSize(1);

    private static bool Matches(Binding binding, Device device) => device.Id == binding.RowId
        && device.UserId == binding.UserId && device.DeviceId == binding.DeviceId
        && CryptographicOperations.FixedTimeEquals(binding.TokenDigest, Digest(device.AccessToken));

    internal void Revoke(string? handle)
    {
        if (handle is not null) _handles.Remove(handle);
    }

    internal User? CurrentUser(HttpContext context)
    {
        if (HasQueryCredential(context.Request)) return null;
        Device? device;
        if (ArtworkRequestAuthority.HasHeader(context.Request))
        {
            device = HeaderSession(context);
        }
        else
        {
            string? handle = context.Request.Cookies[CookieName];
            if (handle?.Length != 64 || !_handles.TryGetValue(handle, out Binding? binding) || binding is null) return null;
            device = devices.GetDevices(new DeviceQuery { UserId = binding.UserId, DeviceId = binding.DeviceId })
                .Items.FirstOrDefault(d => Matches(binding, d));
            if (device is null) Revoke(handle);
        }

        return device is null ? null : GetActiveUser(device.UserId);
    }

    internal User? GetActiveUser(Guid id) =>
        users.GetUserById(id) is { } user && !user.HasPermission(PermissionKind.IsDisabled) ? user : null;

    internal static async Task<bool> ApplyUserPolicyAsync(HttpContext context, User user,
        IAuthorizationService authorization, IAuthorizationPolicyProvider policies)
    {
        // Rebuild these claims from current server records so role or remote policy changes apply on every GET.
        var identity = new ClaimsIdentity([
            new Claim("Jellyfin-UserId", user.Id.ToString("N")), new Claim("Jellyfin-IsApiKey", "False"),
            new Claim(ClaimTypes.Role, user.HasPermission(PermissionKind.IsAdministrator) ? "Administrator" : "User")], "BooksArtwork");
        var principal = new ClaimsPrincipal(identity);
        var policy = await policies.GetDefaultPolicyAsync().ConfigureAwait(false);
        if (!(await authorization.AuthorizeAsync(principal, context, policy.Requirements).ConfigureAwait(false)).Succeeded) return false;
        // ImageController repeats the item lookup with this user's id.
        if (!ArtworkRequestAuthority.HasHeader(context.Request)) context.User = principal;
        return true;
    }

    public void Dispose() => _handles.Dispose();
}
