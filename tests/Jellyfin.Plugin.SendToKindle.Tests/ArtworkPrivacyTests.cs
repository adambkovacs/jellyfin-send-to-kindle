using System.Net.Http.Json;
using System.Reflection;
using System.Threading.Channels;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Net.WebSocketMessages;
using MediaBrowser.Controller.Security;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SendToKindle.Artwork;
using Jellyfin.Plugin.SendToKindle.Authors;
using Jellyfin.Plugin.SendToKindle.Controllers;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Controller.Playlists;
using Jellyfin.Data.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.SendToKindle.Tests;

public sealed class ArtworkPrivacyTests : IDisposable
{
    private readonly User _user = new("reader", "test", "test");
    private readonly Book _book = new() { Id = Guid.NewGuid() };
    private readonly AudioBook _audioBook = new() { Id = Guid.NewGuid() };
    private readonly BookFolder _bookFolder = new() { Id = Guid.NewGuid() };

    private sealed class BookFolder : Folder
    {
        internal Book[] Books { get; set; } = [];
        public override string GetClientTypeName() => "Folder";
        protected override QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query) => new(Books);
    }
    private readonly Person _person = new() { Id = Guid.NewGuid(), Name = "Shared Author" };
    private readonly Movie _movie = new() { Id = Guid.NewGuid() };
    private readonly Device _device;
    private readonly ILibraryManager _library;
    private readonly IDeviceManager _devices;
    private readonly IUserManager _users;
    private readonly ArtworkSessions _sessions;
    private readonly ServiceProvider _services;
    private readonly IAuthenticationManager _keys;
    private readonly ArtworkRequestAuthority _authority;
    private const string ServiceToken = "fixture-catalog-key";
    private bool _keyRevoked;
    private bool _revoked;
    private bool _bookVisible = true;
    private bool _folderVisible = true;

    public ArtworkPrivacyTests()
    {
        _bookFolder.Books = [_book];
        _device = new Device(_user.Id, "web", "1", "browser", "fixture");
        _devices = Proxy<IDeviceManager>((_, args) =>
        {
            var query = (DeviceQuery)args[0]!;
            return new QueryResult<Device>(_revoked || query.UserId != _user.Id ||
                query.AccessToken is not null && query.AccessToken != _device.AccessToken ||
                query.DeviceId is not null && query.DeviceId != _device.DeviceId ? [] : [_device]);
        });
        _users = Proxy<IUserManager>((_, args) => _user.Id.Equals(args[0]) ? _user : null);
        _sessions = new ArtworkSessions(_devices, _users);
        _library = Proxy<ILibraryManager>((method, args) =>
        {
            if (method.Name == "GetPerson") return _person.Name.Equals(args[0]) ? _person : null;
            if (method.Name == "GetItemIds")
            {
                var query = (InternalItemsQuery)args[0]!;
                Assert.Equal(_person.Id, Assert.Single(query.PersonIds));
                Assert.Null(query.User);
                Assert.False(query.GroupByPresentationUniqueKey);
                Assert.Contains(Jellyfin.Data.Enums.BaseItemKind.Book, query.IncludeItemTypes);
                return new[] { _book.Id };
            }
            if (method.Name == "GetCollectionFolders") return new List<Folder>();
            if (method.Name == "GetPeople" && args[0] is Book or AudioBook)
                return new PersonInfo[] { new() { Name = "Credited author", Type = PersonKind.Author, Role = "book-role" } };
            Assert.Equal("GetItemById", method.Name);
            Guid id = (Guid)args[0]!;
            if (args.Length == 2)
            {
                Assert.Same(_user, args[1]);
                if (!_bookVisible && (id == _book.Id || id == _audioBook.Id) || !_folderVisible && id == _bookFolder.Id) return null;
            }
            return id == _bookFolder.Id ? _bookFolder : id == _audioBook.Id ? _audioBook : id == _book.Id ? _book : id == _person.Id ? _person : id == _movie.Id ? _movie : null;
        });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization();
        _services = services.BuildServiceProvider();
        _keys = Proxy<IAuthenticationManager>((_, _) => Task.FromResult<IReadOnlyList<AuthenticationInfo>>(
            _keyRevoked ? [] : [new() { AccessToken = ServiceToken }]));
        _authority = new ArtworkRequestAuthority(_sessions, _keys, _services.GetRequiredService<IAuthorizationService>(),
            _services.GetRequiredService<IAuthorizationPolicyProvider>());
    }

    [Theory]
    [InlineData("Image", "GetItemImage", "GET", "book")]
    [InlineData("Image", "GetItemImageByIndex", "HEAD", "person")]
    [InlineData("Image", "GetItemImage2", "GET", "book")]
    [InlineData("Image", "GetPersonImage", "GET", "name")]
    [InlineData("Image", "GetPersonImageByIndex", "HEAD", "name")]
    [InlineData("Persons", "GetPerson", "GET", "name")]
    [InlineData("UserLibrary", "GetItemLegacy", "GET", "person")]
    public async Task ChecksSessionAndExactBookVisibilityBeforeDownstream(string controller, string action, string method, string target)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        var anonymous = await Run(http, controller, action, target);
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(anonymous).StatusCode);
        Assert.Equal("private, no-store", http.Response.Headers.CacheControl);

        var handle = _sessions.Issue(_device, null);
        http.Request.Headers.Cookie = ArtworkSessions.CookieName + "=" + handle;
        _bookVisible = false;
        Assert.IsType<NotFoundResult>(await Run(http, controller, action, target));
        _bookVisible = true;
        http.Request.Headers.IfNoneMatch = "\"warm-tag\"";
        Assert.Null(await Run(http, controller, action, target));
        Assert.False(http.Request.Headers.ContainsKey("If-None-Match"));
        Assert.Equal(_user.Id.ToString("N"), http.User.FindFirstValue("Jellyfin-UserId"));

        _revoked = true;
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await Run(http, controller, action, target)).StatusCode);
    }

    [Fact]
    public async Task NativeHeaderPolicyRejectsUnregisteredApiKeysDisabledUsersUrlTokensAndMismatchedBrowserUser()
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Headers.Authorization = "fixture-header";
        void Principal(bool key) => http.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("Jellyfin-UserId", _user.Id.ToString("N")), new Claim("Jellyfin-Token", _device.AccessToken),
            new Claim("Jellyfin-IsApiKey", key.ToString())], "test-header"));
        Principal(false);
        Assert.Null(await Run(http, "Image", "GetItemImage", "book"));
        Principal(true);
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await Run(http, "Image", "GetItemImage", "book")).StatusCode);
        Principal(false);
        http.Request.QueryString = new QueryString("?ApiKey=fixture");
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await Run(http, "Image", "GetItemImage", "book")).StatusCode);
        http.Request.QueryString = new QueryString("?booksArtworkUser=anonymous");
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await Run(http, "Image", "GetItemImage", "book")).StatusCode);
        http.Request.QueryString = QueryString.Empty;
        _user.SetPermission(PermissionKind.IsDisabled, true);
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await Run(http, "Image", "GetItemImage", "book")).StatusCode);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("user")]
    [InlineData("actor")]
    [InlineData("both")]
    public async Task NativeServiceKeyReadsCatalogAndPrimaryArtworkWithItsEffectiveScope(string scope)
    {
        string query = scope switch
        {
            "user" => $"?UserId={_user.Id:N}",
            "actor" => $"?actorUserId={_user.Id:D}",
            "both" => $"?UserId={_user.Id:D}&actorUserId={_user.Id:N}&booksArtworkUser={_user.Id:N}",
            _ => "?Fields=Path,People,ProviderIds"
        };
        // The key-only indexer and cover routes do not depend on a household user's ACL.
        _bookVisible = scope != "none";
        var http = ServiceRequest(query);
        http.Request.Headers.IfNoneMatch = "\"warm-cover\"";
        Assert.Null(await Run(http, "Image", "GetItemImage", "book"));
        Assert.Null(await Run(http, "Image", "GetPersonImageByIndex", "name"));
        Assert.False(http.Request.Headers.ContainsKey("If-None-Match"));
        Assert.Equal("private, no-store", http.Response.Headers.CacheControl);
        Assert.Equal(Guid.Empty.ToString("N"), http.User.FindFirstValue("Jellyfin-UserId"));

        var catalog = Assert.IsType<ObjectResult>(await RunDto(http, Catalog(BookDto()), "Items", "GetItems"));
        var projected = Assert.Single(Assert.IsType<QueryResult<BaseItemDto>>(catalog.Value).Items);
        Assert.Equal("catalog-path", projected.Path);
        Assert.Equal("catalog-overview", projected.Overview);
        Assert.Equal("catalog-isbn", projected.ProviderIds["Isbn"]);
        Assert.Equal("catalog-cover", projected.ImageTags[ImageType.Primary]);
        var credit = Assert.Single(projected.People);
        Assert.Equal("Credited author", credit.Name);
        Assert.Equal(PersonKind.Author, credit.Type);
        Assert.StartsWith(BookAuthorDtoFilter.Projection.DisplayIdPrefix, credit.Id.ToString());
        Assert.Null(credit.PrimaryImageTag);
        Assert.Empty(projected.ImageBlurHashes![ImageType.Primary]);
        Assert.Equal("private, no-store", http.Response.Headers.CacheControl);
        if (scope != "none")
        {
            Assert.Null(await Run(ServiceRequest(query), "UserLibrary", "GetItemLegacy", "book", routeUser: _user.Id));
            var detail = Assert.IsType<ObjectResult>(await RunDto(ServiceRequest(query), BookDto(), "UserLibrary", "GetItemLegacy", _user.Id));
            Assert.Equal("catalog-path", Assert.IsType<BaseItemDto>(detail.Value).Path);
        }
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("query-credential")]
    [InlineData("query-only")]
    [InlineData("invalid")]
    [InlineData("empty")]
    [InlineData("empty-guid")]
    [InlineData("duplicate")]
    [InlineData("conflicting")]
    [InlineData("unknown-user")]
    [InlineData("disabled-user")]
    public async Task NativeServiceKeyRejectsMissingCredentialsAndInvalidScopesForCatalogAndArtwork(string scenario)
    {
        string query = scenario switch
        {
            "query-credential" or "query-only" => "?ApiKey=fixture-query-key",
            "invalid" => "?actorUserId=malformed",
            "empty" => "?UserId=",
            "empty-guid" => $"?UserId={Guid.Empty:N}",
            "duplicate" => $"?UserId={_user.Id:N}&userId={_user.Id:N}",
            "conflicting" => $"?actorUserId={_user.Id:N}&booksArtworkUser={Guid.NewGuid():N}",
            "unknown-user" => $"?UserId={Guid.NewGuid():N}",
            "disabled-user" => $"?actorUserId={_user.Id:N}",
            _ => ""
        };
        _keyRevoked = scenario == "revoked";
        if (scenario == "disabled-user") _user.SetPermission(PermissionKind.IsDisabled, true);
        var http = ServiceRequest(query, hasHeader: scenario != "query-only");

        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await Run(http, "Image", "GetItemImage", "book")).StatusCode);
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await RunDto(http, Catalog(BookDto()), "Items", "GetItems")).StatusCode);
        Assert.Equal("private, no-store", http.Response.Headers.CacheControl);
    }

    [Fact]
    public async Task ScopedKeyCannotUseTheUserlessLookupForAHiddenBookOrConflictingLegacyScope()
    {
        _bookVisible = false;
        var http = ServiceRequest($"?actorUserId={_user.Id:N}");
        Assert.IsType<NotFoundResult>(await Run(http, "Image", "GetItemImage", "book"));
        Assert.IsType<NotFoundResult>(await Run(http, "Image", "GetItemImageByIndex", "person"));
        Assert.IsType<NotFoundResult>(await Run(http, "UserLibrary", "GetItemLegacy", "book", routeUser: _user.Id));
        var list = Assert.IsType<ObjectResult>(await RunDto(ServiceRequest($"?actorUserId={_user.Id:N}"), Catalog(BookDto()), "Items", "GetItems"));
        var denied = Assert.IsType<QueryResult<BaseItemDto>>(list.Value);
        Assert.Empty(denied.Items);
        Assert.Equal(0, denied.TotalRecordCount);
        Assert.Equal("private, no-store", http.Response.Headers.CacheControl);

        _bookVisible = true;
        http.Request.QueryString = new QueryString($"?userId={Guid.NewGuid():N}");
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await Run(http, "UserLibrary", "GetItemLegacy", "book", routeUser: _user.Id)).StatusCode);
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await RunDto(http, Catalog(BookDto()),
            "Items", "GetItemsByUserIdLegacy", _user.Id)).StatusCode);
    }

    [Fact]
    public async Task KeyPrivilegeDoesNotReachUnresolvedTargetsNonPrimaryArtworkOrSessionDtos()
    {
        var http = ServiceRequest("");
        Assert.IsType<NotFoundResult>(await Run(http, "Image", "GetItemImage", "unknown"));
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await Run(http, "Image", "GetItemImage", "book", "Backdrop")).StatusCode);
        var sessions = Assert.IsType<ObjectResult>(await RunDto(http, new SessionInfoDto[] { new() { NowPlayingItem = BookDto() } },
            "Session", "GetSessions"));
        Assert.Null(Assert.Single(Assert.IsAssignableFrom<IEnumerable<SessionInfoDto>>(sessions.Value)).NowPlayingItem);
        Assert.Null(_sessions.HeaderSession(http));

        var anonymous = new DefaultHttpContext();
        anonymous.Request.Method = "GET";
        anonymous.Request.QueryString = new QueryString($"?actorUserId={_user.Id:N}");
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await Run(anonymous, "Image", "GetItemImage", "book")).StatusCode);
        var catalog = Assert.IsType<ObjectResult>(await RunDto(anonymous, Catalog(BookDto()), "Items", "GetItems"));
        Assert.Null(Assert.Single(Assert.IsType<QueryResult<BaseItemDto>>(catalog.Value).Items).Path);
    }

    [Fact]
    public async Task ScopedCatalogPrefiltersTheCompleteCohortBeforeCountingAndPagingInMvc()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IWebSocketListener, Jellyfin.Api.WebSocketListeners.SessionInfoWebSocketListener>();
        ArtworkRegistration.AddArtworkPrivacy(builder.Services, true);
        builder.Services.AddSingleton(_library);
        builder.Services.AddSingleton(_sessions);
        builder.Services.AddSingleton(_keys);
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(ArtworkFixture.ItemsController).Assembly);
        int nativeCalls = 0;
        bool empty = false;
        builder.Services.AddSingleton(new ArtworkFixture.NativeCatalog((userId, startIndex, limit, reportTotal) =>
        {
            nativeCalls++;
            Assert.Equal(_user.Id, userId);
            Assert.Equal(0, startIndex);
            Assert.Equal(ScopedCatalogPage.MaxCandidates + 1, limit);
            Assert.True(reportTotal);
            return empty ? new QueryResult<BaseItemDto>() : new QueryResult<BaseItemDto>(
                [BookDto(), new() { Id = _movie.Id, Type = BaseItemKind.Movie, Name = "Film" }, FolderDto()]);
        }));
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.User = ServiceRequest("").User;
            await next();
        });
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        using var client = new HttpClient { BaseAddress = new Uri(Assert.Single(addresses!.Addresses)) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "MediaBrowser Token=fixture-catalog-key");
        async Task<(int Status, QueryResult<BaseItemDto>? Result)> Page(string query)
        {
            using var response = await client.GetAsync("probe/native-items?" + query, TestContext.Current.CancellationToken);
            Assert.True(response.Headers.CacheControl?.Private);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var result = response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(TestContext.Current.CancellationToken) : null;
            return ((int)response.StatusCode, result);
        }

        _bookVisible = false;
        var first = await Page($"ActorUserId={_user.Id:N}&StartIndex=1&Limit=1");
        Assert.Equal(200, first.Status);
        Assert.Equal(1, first.Result!.StartIndex);
        Assert.Equal(2, first.Result.TotalRecordCount);
        var folder = Assert.Single(first.Result.Items);
        Assert.Equal(_bookFolder.Id, folder.Id);
        Assert.Equal("Catalog folder", folder.Name);
        Assert.Empty(folder.ImageTags);
        Assert.Null(folder.ParentPrimaryImageTag);

        var countOnly = await Page($"actorUserId={_user.Id:N}&Limit=0");
        Assert.Equal(200, countOnly.Status);
        Assert.Equal(2, countOnly.Result!.TotalRecordCount);
        Assert.Empty(countOnly.Result.Items);

        var noCount = await Page($"actorUserId={_user.Id:N}&StartIndex=1&Limit=1&EnableTotalRecordCount=false");
        Assert.Equal(200, noCount.Status);
        Assert.Equal(1, noCount.Result!.TotalRecordCount);
        Assert.Single(noCount.Result.Items);

        _folderVisible = false;
        var beyondEnd = await Page($"BooksArtworkUser={_user.Id:N}&StartIndex=29&Limit=1");
        Assert.Equal(200, beyondEnd.Status);
        Assert.Equal(29, beyondEnd.Result!.StartIndex);
        Assert.Equal(1, beyondEnd.Result.TotalRecordCount);
        Assert.Empty(beyondEnd.Result.Items);

        empty = true;
        var emptyPage = await Page($"actorUserId={_user.Id:N}&StartIndex=29&Limit=1");
        Assert.Equal(200, emptyPage.Status);
        Assert.Equal(29, emptyPage.Result!.StartIndex);
        Assert.Equal(0, emptyPage.Result.TotalRecordCount);
        Assert.Empty(emptyPage.Result.Items);

        Assert.Equal(401, (await Page($"actorUserId={_user.Id:N}&ApiKey=fixture")).Status);
        Assert.Equal(401, (await Page("actorUserId=malformed")).Status);
        Assert.Equal(400, (await Page($"actorUserId={_user.Id:N}&limit=1&limit=2")).Status);
        _keyRevoked = true;
        Assert.Equal(401, (await Page($"actorUserId={_user.Id:N}")).Status);
        Assert.Equal(5, nativeCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeyPreservesAllowedFolderNavigationWithNoArtworkAndDeniesIncompleteCohorts(bool scoped)
    {
        _folderVisible = !scoped;
        string query = scoped ? $"?actorUserId={_user.Id:N}" : "";
        var http = ServiceRequest(query);
        var result = Assert.IsType<ObjectResult>(await RunDto(http, Catalog(FolderDto()), "Items", "GetItems"));
        var page = Assert.IsType<QueryResult<BaseItemDto>>(result.Value);
        if (scoped)
        {
            Assert.Empty(page.Items);
            Assert.Equal(0, page.TotalRecordCount);
        }
        else
        {
            var folder = Assert.Single(page.Items);
            Assert.Equal("Catalog folder", folder.Name);
            Assert.Empty(folder.ImageTags);
            Assert.Null(folder.ParentPrimaryImageTag);
        }
        Assert.IsType<NotFoundResult>(await Run(ServiceRequest(query), "Image", "GetItemImage", "folder"));

        var incomplete = new QueryResult<BaseItemDto>(0, ScopedCatalogPage.MaxCandidates + 1, [FolderDto()]);
        var denied = Assert.IsType<StatusCodeResult>(await RunDto(ServiceRequest($"?actorUserId={_user.Id:N}"), incomplete,
            "Items", "GetItems"));
        Assert.Equal(503, denied.StatusCode);
    }

    private BaseItemDto FolderDto() => new()
    {
        Id = _bookFolder.Id,
        Name = "Catalog folder",
        IsFolder = true,
        Type = BaseItemKind.Folder,
        ImageTags = new() { [ImageType.Primary] = "folder-image" },
        ParentPrimaryImageTag = "parent-image"
    };

    private DefaultHttpContext ServiceRequest(string query, bool hasHeader = true)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("Jellyfin-IsApiKey", "True"), new Claim("Jellyfin-UserId", Guid.Empty.ToString("N")),
                new Claim("Jellyfin-Token", ServiceToken), new Claim(ClaimTypes.Role, "Administrator")], "native-fixture"))
        };
        http.Request.Method = "GET";
        http.Request.QueryString = new QueryString(query);
        if (hasHeader) http.Request.Headers.Authorization = "MediaBrowser Token=fixture-catalog-key";
        return http;
    }

    private BaseItemDto BookDto() => new()
    {
        Id = _book.Id,
        Name = "Catalog book",
        Type = BaseItemKind.Book,
        Path = "catalog-path",
        Overview = "catalog-overview",
        ProviderIds = new() { ["Isbn"] = "catalog-isbn" },
        ImageTags = new() { [ImageType.Primary] = "catalog-cover" },
        ImageBlurHashes = new() { [ImageType.Primary] = new() { ["actor-portrait"] = "actor-preview" } },
        People = [new() { Id = _person.Id, Name = _person.Name, Type = PersonKind.Author, PrimaryImageTag = "actor-portrait" }]
    };

    private static QueryResult<BaseItemDto> Catalog(BaseItemDto book) => new(0, 1, [book]);

    private async Task<IActionResult> RunDto(HttpContext http, object value, string controller, string action, Guid? routeUser = null)
    {
        var route = new RouteData();
        if (routeUser is { } user) route.Values["userId"] = user.ToString("N");
        var descriptor = new ControllerActionDescriptor { ControllerName = controller, ActionName = action };
        var actionContext = new ActionContext(http, route, descriptor);
        var resource = new ResourceExecutingContext(actionContext, [], new List<IValueProviderFactory>());
        var gate = new ArtworkFilter(_library, _authority, NullLogger<ArtworkFilter>.Instance);
        IActionResult? result = null;
        await gate.OnResourceExecutionAsync(resource, async () =>
        {
            var context = new ResultExecutingContext(actionContext, [], new ObjectResult(value), new object());
            var artwork = new ArtworkDtoFilter(_library, _authority, NullLogger<ArtworkDtoFilter>.Instance);
            var authors = new BookAuthorDtoFilter(_library, _users, _authority);
            Task<ResultExecutedContext> Executed() => Task.FromResult(new ResultExecutedContext(actionContext, [], context.Result, context.Controller));
            await artwork.OnResultExecutionAsync(context, async () =>
            {
                await authors.OnResultExecutionAsync(context, Executed);
                return await Executed();
            });
            result = context.Result;
            return new ResourceExecutedContext(actionContext, []);
        });
        return resource.Result ?? Assert.IsAssignableFrom<IActionResult>(result);
    }

    [Fact]
    public async Task PublicMovieHeadersPassThroughAndUnknownIdentityFailsClosed()
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Headers.IfNoneMatch = "\"movie\"";
        http.Response.Headers.CacheControl = "public";
        Assert.Null(await Run(http, "Image", "GetItemImage", "movie"));
        Assert.Equal("\"movie\"", http.Request.Headers.IfNoneMatch);
        Assert.Equal("public", http.Response.Headers.CacheControl);
        Assert.Equal(401, Assert.IsType<StatusCodeResult>(await Run(http, "Image", "GetItemImage", "unknown")).StatusCode);
        Assert.Equal("private, no-store", http.Response.Headers.CacheControl);
    }

    [Fact]
    public void HandlesExpireAfterSessionRotationRevocationOrAccountSwitch()
    {
        var http = new DefaultHttpContext();
        string first = _sessions.Issue(_device, null);
        http.Request.Headers.Cookie = ArtworkSessions.CookieName + "=" + first;
        Assert.NotEqual(_device.AccessToken, first);
        Assert.Same(_user, _sessions.CurrentUser(http));
        _device.AccessToken = Guid.NewGuid().ToString("N");
        Assert.Null(_sessions.CurrentUser(http));
        string rotated = _sessions.Issue(_device, first);
        Assert.NotEqual(first, rotated);
        string switched = _sessions.Issue(new Device(Guid.NewGuid(), "web", "1", "other", "other"), rotated);
        Assert.NotEqual(switched, rotated);
        http.Request.Headers.Cookie = ArtworkSessions.CookieName + "=" + rotated;
        Assert.Null(_sessions.CurrentUser(http));
    }

    [Fact]
    public void FolderCollagesRequireEveryContributingBookAndCompleteEnumeration()
    {
        var target = new ArtworkTarget(ArtworkScope.Folder, _book.Id, [_book.Id]);
        Assert.True(target.Visible(_library, _user));
        Assert.False((target with { Books = [_book.Id, Guid.NewGuid()] }).Visible(_library, _user));
        Assert.False((target with { Books = Enumerable.Repeat(_book.Id, 257).ToArray() }).Visible(_library, _user));
    }

    [Theory]
    [InlineData("https", "https://stage.example", "https://stage.example", true)]
    [InlineData("https", "https://other.example", "https://stage.example", false)]
    [InlineData("https", "https://stage.example", null, false)]
    [InlineData("http", "https://stage.example", "https://stage.example", false)]
    public void ExchangeRequiresConfiguredHttpsOriginAndForwardedRequestHost(string scheme, string origin, string? configured, bool expected)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = scheme;
        http.Request.Host = new HostString("stage.example");
        http.Request.Headers.Origin = origin;
        Assert.Equal(expected, ArtworkSessionController.SameOrigin(http.Request, configured));
    }

    [Fact]
    public async Task RegisteredMvcFilterGuardsLoopbackHttpBeforeConditionalsAndOverwritesDownstreamCacheHeaders()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IWebSocketListener, Jellyfin.Api.WebSocketListeners.SessionInfoWebSocketListener>();
        ArtworkRegistration.AddArtworkPrivacy(builder.Services, true);
        Assert.Contains(builder.Services, descriptor => descriptor.ImplementationType == typeof(ArtworkSessionListener));
        builder.Services.AddSingleton(_sessions);
        builder.Services.AddSingleton(_keys);
        builder.Services.AddSingleton(_library);
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(ArtworkFixture.ImageController).Assembly);
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        using var client = new HttpClient { BaseAddress = new Uri(Assert.Single(addresses!.Addresses)) };
        async Task<HttpResponseMessage> Send(Guid id, string? handle)
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, $"probe/Items/{id:N}/Images/Primary/0");
            request.Headers.TryAddWithoutValidation("If-None-Match", "\"fixture\"");
            if (handle is not null) request.Headers.TryAddWithoutValidation("Cookie", ArtworkSessions.CookieName + "=" + handle);
            return await client.SendAsync(request, TestContext.Current.CancellationToken);
        }

        using var anonymous = await Send(_book.Id, null);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.True(anonymous.Headers.CacheControl?.NoStore);
        string cookie = _sessions.Issue(_device, null);
        using var privateArt = await Send(_book.Id, cookie);
        Assert.Equal(System.Net.HttpStatusCode.OK, privateArt.StatusCode);
        Assert.True(privateArt.Headers.CacheControl?.Private);
        Assert.True(privateArt.Headers.CacheControl?.NoStore);
        Assert.Null(privateArt.Headers.ETag);
        Assert.Null(privateArt.Content.Headers.LastModified);
        Assert.Null(privateArt.Headers.Age);
        using var movie = await Send(_movie.Id, null);
        Assert.Equal(System.Net.HttpStatusCode.NotModified, movie.StatusCode);
        Assert.True(movie.Headers.CacheControl?.Public);
        Assert.NotNull(movie.Headers.ETag);
        _revoked = true;
        using var revoked = await Send(_book.Id, cookie);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.True(revoked.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public void AudioPlaylistRemainsPublicAndMixedOrMissingMembersStayProtected()
    {
        var song = new MediaBrowser.Controller.Entities.Audio.Audio { Id = Guid.NewGuid() };
        var playlist = new Playlist { Id = Guid.NewGuid(), LinkedChildren = [LinkedChild.Create(song)] };
        var library = Proxy<ILibraryManager>((method, args) => method.Name switch
        {
            "GetCollectionFolders" => new List<Folder>(),
            "GetItemById" when song.Id.Equals(args[0]) => song,
            "GetItemById" when _book.Id.Equals(args[0]) => _book,
            "GetItemById" => null,
            _ => throw new InvalidOperationException(method.Name)
        });
        Assert.Equal(ArtworkScope.Public, ArtworkTarget.Resolve(library, playlist).Scope);
        playlist.LinkedChildren = [LinkedChild.Create(song), LinkedChild.Create(_book)];
        Assert.Equal(ArtworkScope.Unresolved, ArtworkTarget.Resolve(library, playlist).Scope);
        playlist.LinkedChildren = [new LinkedChild { ItemId = Guid.NewGuid() }];
        Assert.Equal(ArtworkScope.Unresolved, ArtworkTarget.Resolve(library, playlist).Scope);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SerializedListsCreditsAndSessionWrappersRedactOnlyUnauthorizedPortraits(bool bookAuthors)
    {
        var person = new BaseItemDto { Id = _person.Id, Name = _person.Name, Type = BaseItemKind.Person,
            Overview = "private-biography", ImageTags = new() { [ImageType.Primary] = "private-portrait-tag" },
            ImageBlurHashes = new() { [ImageType.Primary] = new() { ["private-portrait-tag"] = "private-portrait-hash" } } };
        var movie = new BaseItemDto { Id = _movie.Id, Type = BaseItemKind.Movie, Name = "Visible film",
            ImageBlurHashes = new() { [ImageType.Primary] = new()
                { ["film-poster"] = "visible-film-hash", ["private-portrait-tag"] = "private-portrait-hash" } },
            People = [new() { Id = person.Id, Name = person.Name, Role = "Visible credit",
                PrimaryImageTag = "private-portrait-tag", ImageBlurHashes = person.ImageBlurHashes }] };
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IWebSocketListener, Jellyfin.Api.WebSocketListeners.SessionInfoWebSocketListener>();
        ArtworkRegistration.AddArtworkPrivacy(builder.Services, true, bookAuthors);
        BookAuthorRegistration.AddBookAuthorProtection(builder.Services, bookAuthors);
        Assert.Contains(builder.Services, descriptor => descriptor.ImplementationType == typeof(ArtworkSessionListener));
        builder.Services.AddSingleton(_library);
        builder.Services.AddSingleton(_sessions);
        builder.Services.AddSingleton(_keys);
        builder.Services.AddSingleton(new ArtworkFixture.PreviewFixture(person, movie, new BaseItem[] { _book, _audioBook, _bookFolder }.Select(book => new BaseItemDto
        {
            Id = book.Id, Type = book.GetBaseItemKind(), ImageTags = new() { [ImageType.Primary] = "private-cover-tag" },
            ImageBlurHashes = new() { [ImageType.Primary] = new() { ["private-cover-tag"] = "private-cover-" + book.GetBaseItemKind() } },
            People = book is Book or AudioBook ? [new() { Id = person.Id, Name = "Credited author", Type = PersonKind.Author,
                Role = "book-role", PrimaryImageTag = "private-portrait-tag", ImageBlurHashes = person.ImageBlurHashes }] : null
        }).ToArray()));
        builder.Services.AddAuthorization();
        builder.Services.AddControllers().AddApplicationPart(typeof(ArtworkFixture.PreviewController).Assembly);
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            if (http.Request.Headers.Authorization == "fixture")
                http.User = new ClaimsPrincipal(new ClaimsIdentity([
                    new Claim("Jellyfin-UserId", _user.Id.ToString("N")), new Claim("Jellyfin-Token", _device.AccessToken),
                    new Claim("Jellyfin-IsApiKey", "False")], "test-header"));
            await next();
        });
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        using var client = new HttpClient { BaseAddress = new Uri(Assert.Single(addresses!.Addresses)) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "fixture");
        async Task<string> Body(string path)
        {
            using var resp = await client.GetAsync("probe/" + path, TestContext.Current.CancellationToken);
            Assert.True(resp.IsSuccessStatusCode, ((int)resp.StatusCode).ToString());
            Assert.True(resp.Headers.CacheControl?.Private);
            Assert.True(resp.Headers.CacheControl?.NoStore);
            return await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        }
        _bookVisible = false;
        var people = await Body("Persons");
        Assert.DoesNotContain("private-", people);
        Assert.DoesNotContain("private-", await Body("Hints"));
        string deniedBooks = await Body("BookSessions");
        Assert.DoesNotContain("private-", deniedBooks);
        Assert.DoesNotContain("Credited author", deniedBooks);
        foreach (string route in new[] { "Movie", "Sessions" })
        {
            string body = await Body(route);
            Assert.Contains("Visible credit", body);
            Assert.Contains("visible-film-hash", body);
            Assert.DoesNotContain("private-", body);
        }
        // This controller returns the exact same objects on subsequent requests.
        _bookVisible = true;
        Assert.Contains("private-biography", await Body("Persons"));
        string bookSessions = await Body("BookSessions");
        foreach (string sensitive in new[] { "private-cover-Book", "private-cover-AudioBook", "private-cover-Folder" })
            Assert.Contains(sensitive, bookSessions);
        Assert.Contains("Credited author", bookSessions);
        Assert.Contains("book-role", bookSessions);
        Assert.Equal(!bookAuthors, bookSessions.Contains("private-portrait-tag", StringComparison.Ordinal));
        Assert.Equal(!bookAuthors, bookSessions.Contains(person.Id.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.Contains("private-portrait-tag", await Body("Hints"));
        Assert.Contains("private-portrait-hash", await Body("Movie"));
        Assert.Contains("private-portrait-hash", await Body("Sessions"));
        _revoked = true;
        Assert.DoesNotContain("private-", await Body("Movie"));
    }

    [Theory]
    [InlineData(CollectionType.playlists)]
    [InlineData(CollectionType.livetv)]
    [InlineData(CollectionType.books)]
    public async Task WithheldCollageRetainsViewNavigationAndLeavesOriginalArtworkIntact(CollectionType type)
    {
        var allowedBook = new Book { Id = Guid.NewGuid() };
        Folder view = type == CollectionType.books
            ? new BookFolder { Id = Guid.NewGuid(), Books = [allowedBook, _book] }
            : new UserView { Id = Guid.NewGuid(), ViewType = type };
        var library = Proxy<ILibraryManager>((method, args) =>
        {
            if (method.Name == "GetCollectionFolders") return new List<Folder>();
            Assert.Equal("GetItemById", method.Name);
            if (view.Id.Equals(args[0])) return view;
            if (allowedBook.Id.Equals(args[0])) return allowedBook;
            if (_book.Id.Equals(args[0])) return args.Length == 2 ? null : _book;
            throw new InvalidOperationException("Unexpected item");
        });
        var original = new BaseItemDto
        {
            Id = view.Id, Name = "Library section", IsFolder = true, Type = view.GetBaseItemKind(), ServerId = "household-server",
            CollectionType = type, Overview = "Library description", ChildCount = 9, ParentId = Guid.NewGuid(),
            ImageTags = new() { [ImageType.Primary] = "withheld-primary" },
            ImageBlurHashes = new() { [ImageType.Primary] = new() { ["withheld-primary"] = "withheld-hash" } },
            BackdropImageTags = ["withheld-backdrop"], ParentBackdropImageTags = ["withheld-inherited"], ParentBackdropItemId = Guid.NewGuid(),
            Chapters = [new() { Name = "Section", StartPositionTicks = 12, ImagePath = "withheld-path", ImageTag = "withheld-chapter" }],
            People = [new() { Id = _person.Id, Name = "Credit", Role = "Role", PrimaryImageTag = "withheld-portrait" }],
            CurrentProgram = new() { Id = Guid.NewGuid(), Type = BaseItemKind.Program, Name = "Broadcast", ParentThumbImageTag = "withheld-program" }
        };
        var projection = new ArtworkDtoFilter.Projection(library, () => Task.FromResult<ArtworkViewer?>(new ArtworkViewer(_user)));
        var result = Assert.IsType<QueryResult<BaseItemDto>>(await projection.ApplyAsync(new QueryResult<BaseItemDto>([original])));
        var safe = Assert.Single(result.Items);
        Assert.True(projection.Private);
        Assert.Equal(type, safe.CollectionType);
        Assert.Equal(original.ServerId, safe.ServerId);
        Assert.Equal(original.Overview, safe.Overview);
        Assert.Equal(original.Id, safe.Id);
        Assert.Equal(original.Type, safe.Type);
        Assert.Equal(original.ParentId, safe.ParentId);
        Assert.Equal(original.ChildCount, safe.ChildCount);
        Assert.Equal("Broadcast", safe.CurrentProgram.Name);
        Assert.Equal("Role", Assert.Single(safe.People).Role);
        Assert.Equal(12, Assert.Single(safe.Chapters).StartPositionTicks);
        Assert.Null(safe.ParentBackdropItemId);
        Assert.DoesNotContain("withheld-", System.Text.Json.JsonSerializer.Serialize(safe));
        Assert.Equal("withheld-primary", original.ImageTags[ImageType.Primary]);
        Assert.Equal("withheld-chapter", original.Chapters[0].ImageTag);
        Assert.Equal("withheld-portrait", original.People[0].PrimaryImageTag);
        Assert.Equal("withheld-program", original.CurrentProgram.ParentThumbImageTag);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task EnabledHostRejectsUnexpectedStockListenerCount(int count)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        for (int i = 0; i < count; i++) builder.Services.AddSingleton<IWebSocketListener, Jellyfin.Api.WebSocketListeners.SessionInfoWebSocketListener>();
        ArtworkRegistration.AddArtworkPrivacy(builder.Services, true);
        builder.Services.AddSingleton(_sessions);
        builder.Services.AddSingleton(_keys);
        builder.Services.AddSingleton(_library);
        builder.Services.AddAuthorization();
        await using var host = builder.Build();
        await Assert.ThrowsAsync<Microsoft.Extensions.Options.OptionsValidationException>(() => host.StartAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public async Task PeriodicSessionsDispatchPreservesVisibilityAndProjectsBookCredits(bool header, bool artworkPrivacy, bool bookAuthors)
    {
        var auth = new AuthorizationInfo { User = _user, Token = _device.AccessToken, IsAuthenticated = true };
        var sent = Channel.CreateUnbounded<IEnumerable<SessionInfoDto>>();
        var connection = Proxy<IWebSocketConnection>((method, args) => method.Name switch
        {
            "get_AuthorizationInfo" => auth,
            "get_State" => System.Net.WebSockets.WebSocketState.Open,
            "get_RemoteEndPoint" => System.Net.IPAddress.Loopback,
            "ApplyRequestCulture" => null,
            "SendAsync" => Send((OutboundWebSocketMessage<IEnumerable<SessionInfoDto>>)args[0]!),
            _ => throw new InvalidOperationException(method.Name)
        });
        Task Send(OutboundWebSocketMessage<IEnumerable<SessionInfoDto>> message)
        {
            Assert.Equal(SessionMessageType.Sessions, message.MessageType);
            return sent.Writer.WriteAsync(message.Data!).AsTask();
        }
        SessionInfo[] current = [];
        EventHandler<SessionEventArgs>? changed = null;
        var manager = Proxy<ISessionManager>((method, args) =>
        {
            if (method.Name == "add_SessionStarted") changed += (EventHandler<SessionEventArgs>)args[0]!;
            if (method.Name == "remove_SessionStarted") changed -= (EventHandler<SessionEventArgs>)args[0]!;
            if (method.Name.StartsWith("add_", StringComparison.Ordinal) || method.Name.StartsWith("remove_", StringComparison.Ordinal)) return null;
            if (method.Name == "get_Sessions") return current;
            if (method.Name != "ToSessionInfoDto") throw new InvalidOperationException(method.Name);
            var session = (SessionInfo)args[0]!;
            return new SessionInfoDto { Id = session.Id, NowViewingItem = session.NowViewingItem, NowPlayingItem = session.NowPlayingItem };
        });
        var playing = new BaseItemDto { Id = _book.Id, Type = BaseItemKind.Book,
            ImageBlurHashes = new() { [ImageType.Primary] = new() { ["tag"] = "private-cover" } },
            People = [new() { Id = _person.Id, Name = _person.Name, Type = PersonKind.Author, PrimaryImageTag = "actor-portrait" }] };
        var film = new BaseItemDto { Id = _movie.Id, Type = BaseItemKind.Movie, Name = "Visible film",
            People = [new() { Id = _person.Id, Name = _person.Name, Type = PersonKind.Actor }] };
        await using var shared = new SessionInfo(manager, NullLogger.Instance)
        {
            Id = "shared", UserId = Guid.NewGuid(), AdditionalUsers = [new SessionUserInfo { UserId = _user.Id }],
            NowPlayingItem = playing, NowViewingItem = film
        };
        await using var unrelated = new SessionInfo(manager, NullLogger.Instance) { Id = "unrelated", UserId = Guid.NewGuid() };
        current = [shared, unrelated];
        var keys = Proxy<IAuthenticationManager>((_, _) => throw new InvalidOperationException("Unexpected API-key lookup"));
        var network = Proxy<INetworkManager>((_, _) => true);
        await using var listener = new ArtworkSessionListener(NullLogger<ArtworkSessionListener>.Instance, manager, _library, _devices, _users, keys, network, _sessions, new(artworkPrivacy, bookAuthors));
        var http = new DefaultHttpContext();
        if (header)
        {
            http.Request.Headers.Authorization = "fixture";
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", _user.Id.ToString("N")),
                new Claim("Jellyfin-Token", _device.AccessToken), new Claim("Jellyfin-IsApiKey", "False")], "fixture"));
        }
        else http.Request.QueryString = new QueryString("?ApiKey=fixture");
        await ((IWebSocketListener)listener).ProcessWebSocketConnectedAsync(connection, http);
        await listener.ProcessMessageAsync(new WebSocketMessageInfo { MessageType = SessionMessageType.SessionsStart, Connection = connection, Data = "0,1" });
        async Task<SessionInfoDto[]> Update()
        {
            changed!(this, new SessionEventArgs());
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            return (await sent.Reader.ReadAsync(timeout.Token)).ToArray();
        }
        var initial = Assert.Single(await Update());
        Assert.Equal("shared", initial.Id);
        Assert.Equal(!artworkPrivacy || header, initial.NowPlayingItem is not null);
        if (initial.NowPlayingItem is { } visible)
        {
            var outputCredit = Assert.Single(visible.People);
            if (bookAuthors) Assert.StartsWith(BookAuthorDtoFilter.Projection.DisplayIdPrefix, outputCredit.Id.ToString());
            else Assert.Equal(_person.Id, outputCredit.Id);
            Assert.Equal(bookAuthors ? null : "actor-portrait", visible.People[0].PrimaryImageTag);
        }
        Assert.Equal("Visible film", initial.NowViewingItem?.Name);
        _bookVisible = false;
        var restricted = Assert.Single(await Update());
        Assert.Equal(!artworkPrivacy, restricted.NowPlayingItem is not null);
        Assert.Equal(_person.Id, Assert.Single(restricted.NowViewingItem!.People).Id);
        Assert.Equal("Visible film", restricted.NowViewingItem?.Name);
        Assert.Same(playing, shared.NowPlayingItem);
        _revoked = true;
        Assert.Equal(_person.Id, playing.People[0].Id);
        var afterRevocation = await Update();
        if (artworkPrivacy) Assert.Empty(afterRevocation);
        else Assert.Single(afterRevocation);
        await listener.ProcessMessageAsync(new WebSocketMessageInfo { MessageType = SessionMessageType.SessionsStop, Connection = connection });
    }

    private async Task<IActionResult?> Run(HttpContext http, string controller, string action, string target,
        string imageType = "Primary", Guid? routeUser = null)
    {
        var route = new RouteData();
        if (controller == "Image") route.Values["imageType"] = imageType;
        if (routeUser is { } user) route.Values["userId"] = user.ToString("N");
        if (target == "name") route.Values["name"] = _person.Name;
        else route.Values["itemId"] = (target == "book" ? _book.Id : target == "person" ? _person.Id : target == "movie" ? _movie.Id : target == "folder" ? _bookFolder.Id : Guid.Empty).ToString("N");
        var descriptor = new ControllerActionDescriptor { ControllerName = controller, ActionName = action };
        var actionContext = new ActionContext(http, route, descriptor);
        var filters = new List<IFilterMetadata>();
        var context = new ResourceExecutingContext(actionContext, filters, new List<IValueProviderFactory>());
        var filter = new ArtworkFilter(_library, _authority, NullLogger<ArtworkFilter>.Instance);
        await filter.OnResourceExecutionAsync(context, () => Task.FromResult(new ResourceExecutedContext(actionContext, filters)));
        return context.Result;
    }

    private static T Proxy<T>(Func<MethodInfo, object?[], object?> handler) where T : class
    {
        T proxy = DispatchProxy.Create<T, SendToKindleControllerTests.StubProxy>();
        ((SendToKindleControllerTests.StubProxy)(object)proxy).Handler = handler;
        return proxy;
    }

    public void Dispose()
    {
        _sessions.Dispose();
        _services.Dispose();
    }
}
