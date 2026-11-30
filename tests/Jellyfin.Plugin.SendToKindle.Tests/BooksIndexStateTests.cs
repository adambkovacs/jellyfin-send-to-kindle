using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SendToKindle.Artwork;
using Jellyfin.Plugin.SendToKindle.Controllers;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Security;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SendToKindle.Tests;

public sealed class BooksIndexStateTests : IDisposable
{
    private readonly User _user = new("index-admin", "test", "test");
    private readonly Book _book = new() { Id = Guid.NewGuid(), Path = Path.Combine(Path.GetTempPath(), "index-fixture.epub") };
    private readonly Book _cachedBook = new();
    private readonly Device _device;
    private readonly ArtworkSessions _sessions;
    private readonly BooksIndexStateController _controller;
    private bool _revoked;
    private bool _bookAvailable = true;
    private bool _apiKey;
    private int _lookups;
    private const string ServiceToken = "synthetic-index-service-token";

    public BooksIndexStateTests()
    {
        _user.SetPermission(PermissionKind.IsAdministrator, true);
        _device = new Device(_user.Id, "index", "1", "index", "fixture");
        var users = Proxy<IUserManager>((_, args) => Equals(args[0], _user.Id) ? _user : null);
        var devices = Proxy<IDeviceManager>((_, args) =>
        {
            var query = (DeviceQuery)args[0]!;
            return new QueryResult<Device>(!_revoked && query.UserId == _user.Id && query.AccessToken == _device.AccessToken ? [_device] : []);
        });
        _sessions = new ArtworkSessions(devices, users);
        var library = Proxy<ILibraryManager>((method, args) =>
        {
            _lookups++;
            if (method.Name == nameof(ILibraryManager.RetrieveItem))
            {
                Assert.Equal(_book.Id, Assert.Single(args));
                return _bookAvailable ? _book : null;
            }
            Assert.Equal(nameof(ILibraryManager.GetItemById), method.Name);
            Assert.Equal(typeof(Book), Assert.Single(method.GetGenericArguments()));
            Assert.Equal(_book.Id, args[0]);
            Assert.Same(_apiKey ? null : _user, args[1]);
            return _bookAvailable ? _cachedBook : null;
        });
        var keys = Proxy<IAuthenticationManager>((_, _) => Task.FromResult<IReadOnlyList<AuthenticationInfo>>(
            _revoked ? [] : [new() { AccessToken = ServiceToken }]));
        _controller = new BooksIndexStateController(library, _sessions, keys)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        Authenticate(false);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReadsExactRefreshTicksWithAdminOrServiceHeaderAndNoOtherFields(bool apiKey, bool neverRefreshed)
    {
        Authenticate(apiKey);
        _book.DateLastRefreshed = neverRefreshed ? default : new DateTime(638999123456789012, DateTimeKind.Utc);
        _book.DateLastSaved = DateTime.UtcNow;
        _cachedBook.DateLastRefreshed = DateTime.UtcNow.AddHours(1);
        var response = Assert.IsType<JsonResult>(await _controller.GetIndexState(_book.Id.ToString("N")));
        Assert.Equal(200, response.StatusCode);
        var state = Assert.IsType<BooksIndexStateController.IndexState>(response.Value);
        Assert.Equal(_book.DateLastRefreshed.Ticks, state.RefreshTicks);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(response.Value, (JsonSerializerOptions)response.SerializerSettings!));
        Assert.Equal(["bookId", "refreshTicks"], json.RootElement.EnumerateObject().Select(field => field.Name));
        Assert.Equal(state.RefreshTicks, json.RootElement.GetProperty("refreshTicks").GetInt64());
        Assert.Equal("private, no-store", _controller.Response.Headers.CacheControl.ToString());
        Assert.Equal(2, _lookups);
    }

    [Theory]
    [InlineData("anonymous", 401)]
    [InlineData("reader", 403)]
    [InlineData("revoked-user", 401)]
    [InlineData("revoked-key", 401)]
    [InlineData("disabled", 401)]
    [InlineData("cookie-only", 401)]
    [InlineData("query-token", 400)]
    public async Task RejectsUnauthorizedTransportOrLivePrincipalBeforeLookup(string scenario, int status)
    {
        switch (scenario)
        {
            case "anonymous": _controller.HttpContext.User = new ClaimsPrincipal(); break;
            case "reader": _user.SetPermission(PermissionKind.IsAdministrator, false); break;
            case "revoked-user": _revoked = true; break;
            case "revoked-key": Authenticate(true); _revoked = true; break;
            case "disabled": _user.SetPermission(PermissionKind.IsDisabled, true); break;
            case "cookie-only": _controller.Request.Headers.Clear(); break;
            case "query-token": _controller.Request.QueryString = new QueryString("?api_key=synthetic"); break;
        }
        Assert.Equal(status, Assert.IsType<JsonResult>(await _controller.GetIndexState(_book.Id.ToString("N"))).StatusCode);
        Assert.Equal(0, _lookups);
        Assert.Equal("private, no-store", _controller.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData("missing-or-nonbook")]
    [InlineData("virtual")]
    [InlineData("relative-path")]
    public async Task RequiresRealAccessibleBook(string scenario)
    {
        if (scenario == "missing-or-nonbook") _bookAvailable = false;
        if (scenario == "virtual") _book.IsVirtualItem = true;
        if (scenario == "relative-path") _book.Path = "relative.epub";
        Assert.Equal(404, Assert.IsType<JsonResult>(await _controller.GetIndexState(_book.Id.ToString("N"))).StatusCode);
    }

    private void Authenticate(bool apiKey)
    {
        _apiKey = apiKey;
        string token = apiKey ? ServiceToken : _device.AccessToken;
        _controller.Request.Headers["X-Emby-Token"] = token;
        _controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("Jellyfin-IsApiKey", apiKey.ToString()), new Claim("Jellyfin-UserId", _user.Id.ToString("N")),
            new Claim("Jellyfin-Token", token)], "fixture"));
    }

    private static T Proxy<T>(Func<MethodInfo, object?[], object?> invoke) where T : class
    {
        T proxy = DispatchProxy.Create<T, Invocation>();
        ((Invocation)(object)proxy).Handler = invoke;
        return proxy;
    }

    public class Invocation : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Handler { get; set; } = null!;
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args ?? []);
    }

    public void Dispose() => _sessions.Dispose();
}
