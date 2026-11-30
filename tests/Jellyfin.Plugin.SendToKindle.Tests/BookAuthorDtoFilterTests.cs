using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.SendToKindle.Artwork;
using Jellyfin.Plugin.SendToKindle.Authors;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Security;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SendToKindle.Tests;

public sealed class BookAuthorDtoFilterTests
{
    private readonly Book _book = new() { Id = Guid.NewGuid() };
    private readonly AudioBook _audioBook = new() { Id = Guid.NewGuid() };
    private readonly Movie _movie = new() { Id = Guid.NewGuid() };
    private readonly UserView _booksView = new() { Id = Guid.NewGuid(), ViewType = CollectionType.books };
    private readonly UserView _moviesView = new() { Id = Guid.NewGuid(), ViewType = CollectionType.movies };
    private readonly Guid _personId = Guid.NewGuid();

    [Theory]
    [InlineData(BaseItemKind.Book)]
    [InlineData(BaseItemKind.AudioBook)]
    public void ProjectsCreditsWithoutChangingOriginalOrBookArtwork(BaseItemKind kind)
    {
        var original = WithCredit(kind, kind == BaseItemKind.Book ? _book.Id : _audioBook.Id);
        var movie = WithCredit(BaseItemKind.Movie, _movie.Id);
        var person = PersonDto();

        var projection = ProjectionFor(Library());
        var detail = Assert.IsType<BaseItemDto>(projection.Apply(original));
        AssertSafeCredit(detail);
        Assert.Equal("book-cover", detail.ImageTags[ImageType.Primary]);
        Assert.Equal("book-cover-hash", Assert.Single(detail.ImageBlurHashes[ImageType.Primary]).Value);
        Assert.Equal("book-description", detail.Overview);
        Assert.Equal("actor-portrait-hash", original.ImageBlurHashes[ImageType.Primary]["actor-portrait-tag"]);
        Assert.Equal(_personId, Assert.Single(original.People).Id);
        string json = JsonSerializer.Serialize(detail);
        Assert.DoesNotContain("actor-", json, StringComparison.Ordinal);
        Assert.DoesNotContain(_personId.ToString(), json, StringComparison.OrdinalIgnoreCase);

        var list = Assert.IsType<QueryResult<BaseItemDto>>(projection.Apply(new QueryResult<BaseItemDto>(30, 400, [movie, original, person])));
        Assert.Equal(30, list.StartIndex);
        Assert.Equal(400, list.TotalRecordCount);
        Assert.Same(movie, list.Items[0]);
        AssertSafeCredit(list.Items[1]);
        Assert.Same(person, list.Items[2]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WorkCreditedAliasesSurviveBothImportOrdersAndWritersKeepSeparateKeys(bool filmFirst)
    {
        const string creditedName = "Sam Jr.";
        string globalName = filmFirst ? "Sam Jr" : creditedName;
        PersonInfo[] recordedCredits =
        [
            new() { Name = creditedName, Type = PersonKind.Writer, Role = "Author", SortOrder = 0 },
            new() { Name = "Second Writer", Type = PersonKind.Writer, Role = "Coauthor", SortOrder = 1 }
        ];
        var detail = WithCredit(BaseItemKind.Book, _book.Id);
        // Jellyfin resolves the same path for both spellings but AttachPeople requires
        // an exact (case-insensitive) name match against the shared Person.
        detail.People = filmFirst ? [] : [new() { Id = _personId, Name = globalName,
            Type = PersonKind.Writer, Role = "Author", PrimaryImageTag = "actor-portrait-tag" }];
        if (filmFirst) detail.ImageBlurHashes[ImageType.Primary].Remove("actor-portrait-tag");
        var movie = WithCredit(BaseItemKind.Movie, _movie.Id);
        movie.People[0].Name = globalName;
        var projection = ProjectionFor(Library(recordedCredits));

        var book = Assert.IsType<BaseItemDto>(projection.Apply(detail));
        Assert.Collection(book.People,
            first => AssertCredit(first, creditedName, PersonKind.Writer, "Author"),
            second => AssertCredit(second, "Second Writer", PersonKind.Writer, "Coauthor"));
        Assert.NotEqual(book.People[0].Id, book.People[1].Id);
        Assert.NotEqual(_personId, book.People[0].Id);
        Assert.DoesNotContain("actor-", JsonSerializer.Serialize(book), StringComparison.Ordinal);
        Assert.Same(movie, projection.Apply(movie));
        Assert.Equal(_personId, movie.People[0].Id);

        var omitted = new BaseItemDto { Id = _book.Id, Type = BaseItemKind.Book };
        Assert.Same(omitted, projection.Apply(omitted));
        Assert.Null(omitted.People);
        var otherWork = WithCredit(BaseItemKind.AudioBook, _audioBook.Id);
        var audioBook = Assert.IsType<BaseItemDto>(projection.Apply(otherWork));
        Assert.NotEqual(book.People[0].Id, audioBook.People[0].Id);
    }

    [Fact]
    public void ProjectsNestedSessionsByTheirLibraryItemAndPreservesPrivacyStrippedItems()
    {
        // The sender used an incorrect Type. The stored library item determines the projection.
        var playing = WithCredit(BaseItemKind.Movie, _audioBook.Id);
        var movie = WithCredit(BaseItemKind.Book, _movie.Id);
        var session = new SessionInfoDto { Id = "fixture", NowPlayingItem = playing, NowViewingItem = movie };
        var clientSuppliedEmpty = new SessionInfoDto { NowPlayingItem = new BaseItemDto { Id = _book.Id, People = [] } };
        var blocked = new SessionInfoDto { Id = "blocked", NowPlayingItem = null,
            NowViewingItem = new BaseItemDto { Id = _book.Id, Type = BaseItemKind.Book, Name = "Visible name only" } };
        var auth = new AuthenticationResult { AccessToken = "fixture-token", SessionInfo = session };

        var projection = ProjectionFor(Library());
        var results = Assert.IsType<SessionInfoDto[]>(projection.Apply(new[] { session, blocked, clientSuppliedEmpty }));
        AssertSafeCredit(results[0].NowPlayingItem!);
        Assert.Same(movie, results[0].NowViewingItem);
        Assert.Same(blocked, results[1]);
        Assert.Null(results[1].NowPlayingItem);
        Assert.Null(results[1].NowViewingItem!.People);
        Assert.Same(clientSuppliedEmpty, results[2]);
        Assert.Empty(results[2].NowPlayingItem!.People);
        Assert.Same(playing, session.NowPlayingItem);
        Assert.Equal(_personId, playing.People[0].Id);

        var login = Assert.IsType<AuthenticationResult>(projection.Apply(auth));
        Assert.Equal(auth.AccessToken, login.AccessToken);
        AssertSafeCredit(login.SessionInfo.NowPlayingItem!);

        var program = new BaseItemDto { Type = BaseItemKind.Program, CurrentProgram = WithCredit(BaseItemKind.Book, _book.Id) };
        var nested = Assert.IsType<BaseItemDto>(projection.Apply(program));
        AssertSafeCredit(nested.CurrentProgram);
        Assert.NotSame(nested, program);
    }

    [Theory]
    [InlineData("GetPersons", "books", true)]
    [InlineData("GetPersons", "work", true)]
    [InlineData("GetPersons", "movies", false)]
    [InlineData("GetPersons", "global", false)]
    [InlineData("GetPerson", "books", false)]
    public async Task WithholdsScopedAuthorIndexWithoutAnEffectiveViewer(string action, string target, bool redacted)
    {
        var person = PersonDto();
        var second = new BaseItemDto { Name = "Another Author", Id = Guid.NewGuid(), Type = BaseItemKind.Person };
        var result = new ObjectResult(new QueryResult<BaseItemDto>(15, 80, [person, second]));
        var http = new DefaultHttpContext();
        http.Request.QueryString = target switch
        {
            "books" => new QueryString($"?parentId={_booksView.Id:N}&personTypes=Author"),
            "work" => new QueryString($"?appearsInItemId={_audioBook.Id:N}"),
            "movies" => new QueryString($"?parentId={_moviesView.Id:N}&personTypes=Author"),
            _ => new QueryString("?personTypes=Author")
        };
        var descriptor = new ControllerActionDescriptor { ControllerName = "Persons", ActionName = action };
        var actionContext = new ActionContext(http, new RouteData(), descriptor);
        var context = new ResultExecutingContext(actionContext, [], result, new object());
        var filter = new BookAuthorDtoFilter(Library());
        await filter.OnResultExecutionAsync(context, () => Task.FromResult(new ResultExecutedContext(actionContext, [], context.Result, context.Controller)));
        var response = Assert.IsType<QueryResult<BaseItemDto>>(result.Value);
        Assert.Equal(15, response.StartIndex);
        if (redacted)
        {
            Assert.Empty(response.Items);
            Assert.Equal(0, response.TotalRecordCount);
            return;
        }

        Assert.Equal(80, response.TotalRecordCount);
        Assert.Same(person, response.Items[0]);
        Assert.Same(second, response.Items[1]);
    }

    [Theory]
    [InlineData("", 1, 2, "Sam Jr.")]
    [InlineData("&nameStartsWith=s", 0, 1, "Sam Jr.")]
    [InlineData("&filters=IsFavorite", 0, 1, "Ada Author")]
    public async Task AuthorIndexRecoversVisibleAliasesBeforeFilteringAndPaging(string filters, int start, int total, string name)
    {
        var user = new User("reader", "test", "test");
        var hidden = new Book { Id = Guid.NewGuid() };
        var folder = new AuthorFolder([_book, _audioBook, hidden, _movie]) { Id = Guid.NewGuid() };
        var library = Proxy<ILibraryManager>((method, args) =>
        {
            if (method.Name == "GetItemById")
            {
                if (args.Length == 1) return folder.Id.Equals(args[0]) ? folder : null;
                Assert.Same(user, args[1]);
                if (folder.Id.Equals(args[0])) return folder;
                if (_book.Id.Equals(args[0])) return _book;
                if (_audioBook.Id.Equals(args[0])) return _audioBook;
                Assert.Equal(hidden.Id, args[0]);
                return null;
            }
            if (method.Name == "GetPeopleByItems")
            {
                Assert.Equal(new[] { _book.Id, _audioBook.Id }, Assert.IsAssignableFrom<IReadOnlyList<Guid>>(args[0]));
                return new Dictionary<Guid, IReadOnlyList<PersonInfo>>
                {
                    [_book.Id] = [new() { Name = "Sam Jr.", Type = PersonKind.Author }, new() { Name = "Unrelated Director", Type = PersonKind.Director }],
                    [_audioBook.Id] = [new() { Name = "Ada Author", Type = PersonKind.Author }]
                };
            }

            if (method.Name == "GetPerson") return null;
            Assert.Equal("GetPeople", method.Name);
            Assert.True(Assert.IsType<InternalPeopleQuery>(args[0]).IsFavorite);
            return new PersonInfo[] { new() { Name = "Ada Author" } };
        });

        var users = Proxy<IUserManager>((_, args) => user.Id.Equals(args[0]) ? user : null);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", user.Id.ToString())], "fixture"))
        };
        http.Request.QueryString = new QueryString($"?parentId={folder.Id}&personTypes=Author&startIndex={start}&limit=1{filters}");
        var descriptor = new ControllerActionDescriptor { ControllerName = "Persons", ActionName = "GetPersons" };
        var actionContext = new ActionContext(http, new RouteData(), descriptor);
        var stock = new QueryResult<BaseItemDto>(start, 1, []);
        var result = new ObjectResult(stock);
        var context = new ResultExecutingContext(actionContext, [], result, new object());
        await new BookAuthorDtoFilter(library, users).OnResultExecutionAsync(context,
            () => Task.FromResult(new ResultExecutedContext(actionContext, [], context.Result, context.Controller)));

        var projected = Assert.IsType<QueryResult<BaseItemDto>>(result.Value);
        Assert.Equal(start, projected.StartIndex);
        Assert.Equal(total, projected.TotalRecordCount);
        var item = Assert.Single(projected.Items);
        Assert.Equal(name, item.Name);
        Assert.StartsWith(BookAuthorDtoFilter.Projection.DisplayIdPrefix, item.Id.ToString());
        Assert.Equal("private, no-store", http.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveredBookCreditsUseTheEffectiveUserForNormalizedPersonPolicy(bool legacyRoute)
    {
        var administrator = new User("admin", "test", "test");
        var reader = new User("reader", "test", "test");
        reader.SetPreference(PreferenceKind.BlockedTags, ["blocked-author"]);
        var library = Proxy<ILibraryManager>((method, args) => method.Name switch
        {
            "GetItemById" when args.Length == 2 && ReferenceEquals(args[1], reader) => _book,
            "GetItemById" when args.Length == 1 => _book,
            "GetPeople" => AliasCredits(),
            "GetPerson" => (string?)args[0] == "Sam Jr." ? new TaggedPerson(reader) : null,
            _ => throw new InvalidOperationException(method.Name)
        });
        var users = Proxy<IUserManager>((_, args) => reader.Id.Equals(args[0]) ? reader : null);
        var http = new DefaultHttpContext { User = Principal(administrator.Id, false, administrator: true) };
        var route = new RouteData();
        if (legacyRoute) route.Values["userId"] = reader.Id.ToString("N");
        else http.Request.QueryString = new QueryString($"?userId={reader.Id:N}");
        var original = new BaseItemDto { Id = _book.Id, Type = BaseItemKind.Book, People = [] };
        var projected = Assert.IsType<BaseItemDto>(await RunFilter(library, users, http, original, "UserLibrary", "GetItem", route));
        AssertCredit(Assert.Single(projected.People), "Ada Author", PersonKind.Author, "Coauthor");
    }

    [Theory]
    [InlineData("target", false, 1)]
    [InlineData("none", false, 2)]
    [InlineData("target", true, 0)]
    [InlineData("unknown", false, 0)]
    [InlineData("disabled", false, 0)]
    [InlineData("paged", false, 3)]
    public async Task ApiKeyAuthorIndexUsesOnlyItsEffectiveUserScope(string target, bool bookHidden, int count)
    {
        var reader = new User("reader", "test", "test");
        bool paged = target == "paged";
        if (!paged) reader.SetPreference(PreferenceKind.BlockedTags, ["blocked-author"]);
        if (target == "disabled") reader.SetPermission(PermissionKind.IsDisabled, true);
        bool untargeted = target == "none";
        var library = Proxy<ILibraryManager>((method, args) =>
        {
            if (method.Name == "GetItemById")
            {
                if (args.Length == 1) return _book;
                Assert.Equal(_book.Id, args[0]);
                Assert.Same(untargeted ? null : reader, args[1]);
                return bookHidden ? null : _book;
            }
            if (method.Name == "GetPeopleByItems")
            {
                Assert.Equal(_book.Id, Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<Guid>>(args[0])));
                return new Dictionary<Guid, IReadOnlyList<PersonInfo>>
                {
                    [_book.Id] = paged ? [.. AliasCredits(), new() { Name = "Bea Writer", Type = PersonKind.Author }] : AliasCredits()
                };
            }

            Assert.Equal("GetPerson", method.Name);
            Assert.False(untargeted);
            return (string?)args[0] == "Sam Jr." ? new TaggedPerson(reader) : null;
        });
        var users = Proxy<IUserManager>((_, args) =>
        {
            Assert.False(untargeted);
            return reader.Id.Equals(args[0]) ? reader : null;
        });
        const string token = "fixture-author-index-key";
        var http = new DefaultHttpContext { User = Principal(Guid.Empty, true, administrator: true) };
        ((ClaimsIdentity)http.User.Identity!).AddClaim(new Claim("Jellyfin-Token", token));
        http.Request.Headers.Authorization = "MediaBrowser Token=fixture-author-index-key";
        http.Request.Method = "GET";
        using var sessions = new ArtworkSessions(Proxy<IDeviceManager>((_, _) => throw new InvalidOperationException()), users);
        var keys = Proxy<IAuthenticationManager>((_, _) => Task.FromResult<IReadOnlyList<MediaBrowser.Controller.Security.AuthenticationInfo>>(
            [new() { AccessToken = token }]));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization();
        using var provider = services.BuildServiceProvider();
        var authority = new ArtworkRequestAuthority(sessions, keys, provider.GetRequiredService<IAuthorizationService>(),
            provider.GetRequiredService<IAuthorizationPolicyProvider>());
        string requested = untargeted ? "" : $"&userId={(target == "unknown" ? Guid.NewGuid() : reader.Id):N}";
        http.Request.QueryString = new QueryString($"?appearsInItemId={_book.Id:N}&personTypes=Author{requested}");
        var original = new QueryResult<BaseItemDto>([PersonDto()]);
        if (paged)
        {
            http.Request.QueryString = new QueryString(http.Request.QueryString.Value + "&startIndex=1&limit=1");
            var viewer = await authority.GetApiKeyViewerAsync(http, new RouteData());
            var descriptor = new ControllerActionDescriptor { ControllerName = "Persons", ActionName = "GetPersons" };
            Assert.True(ArtworkRequestAuthority.PrepareCatalogRead(http, descriptor, Assert.IsType<ArtworkViewer>(viewer)));
            Assert.Equal((ScopedCatalogPage.MaxCandidates + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                http.Request.Query["limit"].ToString());
            original.StartIndex = 1; // The artwork filter restored the original offset.
        }
        var projected = Assert.IsType<QueryResult<BaseItemDto>>(await RunFilter(library, users, http, original, "Persons", "GetPersons", authority: authority));
        Assert.Equal(count, projected.TotalRecordCount);
        if (paged)
        {
            Assert.Equal(1, projected.StartIndex);
            Assert.Equal("Bea Writer", Assert.Single(projected.Items).Name);
        }
        else
        {
            Assert.Equal(count, projected.Items.Count);
            if (count > 0)
                Assert.Equal("Ada Author", projected.Items[0].Name);
            if (count == 2)
                Assert.Equal("Sam Jr.", projected.Items[1].Name);
        }
        Assert.DoesNotContain("actor-", JsonSerializer.Serialize(projected), StringComparison.Ordinal);
    }

    private static PersonInfo[] AliasCredits() =>
    [
        new() { Name = "Sam Jr.", Type = PersonKind.Author, Role = "Author" },
        new() { Name = "Ada Author", Type = PersonKind.Author, Role = "Coauthor" }
    ];

    private sealed class TaggedPerson(User reader) : Person
    {
        public override bool IsVisible(User user, bool skipAllowedTagsCheck = false)
        {
            Assert.Same(reader, user);
            return !user.GetPreference(PreferenceKind.BlockedTags).Contains("blocked-author");
        }
    }

    private static ClaimsPrincipal Principal(Guid userId, bool apiKey, bool administrator) =>
        new(new ClaimsIdentity([
            new Claim("Jellyfin-UserId", userId.ToString("N")),
            new Claim("Jellyfin-IsApiKey", apiKey.ToString()),
            new Claim(ClaimTypes.Role, administrator ? "Administrator" : "User")
        ], "fixture"));

    private static async Task<object?> RunFilter(ILibraryManager library, IUserManager users, HttpContext http, object value,
        string controller, string action, RouteData? route = null, ArtworkRequestAuthority? authority = null)
    {
        var descriptor = new ControllerActionDescriptor { ControllerName = controller, ActionName = action };
        var actionContext = new ActionContext(http, route ?? new RouteData(), descriptor);
        var result = new ObjectResult(value);
        var context = new ResultExecutingContext(actionContext, [], result, new object());
        await new BookAuthorDtoFilter(library, users, authority).OnResultExecutionAsync(context,
            () => Task.FromResult(new ResultExecutedContext(actionContext, [], context.Result, context.Controller)));
        return result.Value;
    }

    private static BookAuthorDtoFilter.Projection ProjectionFor(ILibraryManager library) =>
        new(library, () => new BookAuthorViewer(library, null));

    private sealed class AuthorFolder(BaseItem[] works) : Folder, IHasCollectionType
    {
        public CollectionType? CollectionType => Jellyfin.Data.Enums.CollectionType.books;
        protected override QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query)
        {
            Assert.NotNull(query.User);
            Assert.True(query.Recursive);
            Assert.Equal(new[] { BaseItemKind.Book, BaseItemKind.AudioBook }, query.IncludeItemTypes);
            return new(works);
        }
    }

    private static void AssertSafeCredit(BaseItemDto item) =>
        AssertCredit(Assert.Single(item.People), "Shared Author", PersonKind.Author, "Credited role");

    private static void AssertCredit(BaseItemPerson credit, string name, PersonKind type, string role)
    {
        Assert.Equal(name, credit.Name);
        Assert.Equal(type, credit.Type);
        Assert.Equal(role, credit.Role);
        Assert.StartsWith(BookAuthorDtoFilter.Projection.DisplayIdPrefix, credit.Id.ToString());
        Assert.Null(credit.PrimaryImageTag);
        Assert.Null(credit.ImageBlurHashes);
    }

    private BaseItemDto WithCredit(BaseItemKind kind, Guid id) => new()
    {
        Id = id, Name = "Fixture title", Type = kind, Overview = "book-description",
        ImageTags = new() { [ImageType.Primary] = "book-cover" },
        ImageBlurHashes = new() { [ImageType.Primary] = new() { ["book-cover"] = "book-cover-hash", ["actor-portrait-tag"] = "actor-portrait-hash" } },
        People = [new BaseItemPerson
        {
            Id = _personId, Name = "Shared Author", Type = PersonKind.Author, Role = "Credited role", PrimaryImageTag = "actor-portrait-tag",
            ImageBlurHashes = new() { [ImageType.Primary] = new() { ["actor-portrait-tag"] = "actor-portrait-hash" } }
        }]
    };

    private BaseItemDto PersonDto() => new()
    {
        Name = "Shared Author", Id = _personId, Type = BaseItemKind.Person, Overview = "actor-biography", ServerId = "fixture-server",
        ImageTags = new() { [ImageType.Primary] = "actor-portrait-tag" },
        ProviderIds = new() { ["Tmdb"] = "actor-provider" },
        ExternalUrls = [new() { Name = "TMDB", Url = "https://fixture.test/actor-link" }]
    };

    private ILibraryManager Library(PersonInfo[]? credits = null) => Proxy<ILibraryManager>((method, args) => method.Name switch
        {
            "GetItemById" => new BaseItem[] { _book, _audioBook, _movie, _booksView, _moviesView }.SingleOrDefault(item => item.Id.Equals(args[0])),
            "GetPeople" when args[0] is Book or AudioBook => credits ?? [new PersonInfo
                { Name = "Shared Author", Type = PersonKind.Author, Role = "Credited role" }],
            "GetContentType" => ((IHasCollectionType)args[0]!).CollectionType,
            _ => throw new InvalidOperationException(method.Name)
        });

    private static T Proxy<T>(Func<MethodInfo, object?[], object?> handler) where T : class
    {
        var result = DispatchProxy.Create<T, SendToKindleControllerTests.StubProxy>();
        ((SendToKindleControllerTests.StubProxy)(object)result).Handler = handler;
        return result;
    }
}
