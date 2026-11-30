using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.SendToKindle.Authors;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.SendToKindle.Tests;

public sealed class BookAuthorMetadataServiceTests
{
    private const string Name = "Synthetic Author";
    private const string Alias = "Synthetic:Author";
    private static readonly Guid PersonId = Guid.NewGuid();

    [Theory]
    [InlineData(BaseItemKind.Book)]
    [InlineData(BaseItemKind.AudioBook)]
    public async Task FirstRefreshUsesPersistedCreditEvenWithoutAPersonRow(BaseItemKind kind)
    {
        var fixture = new RefreshFixture();
        fixture.Credits[Alias] = [kind];
        var options = new MetadataRefreshOptions(directoryService: null);

        Assert.True(fixture.Service.CanRefreshPrimary(typeof(Person)));
        Assert.True(fixture.Service.CanRefresh(fixture.Person));
        Assert.False(fixture.Service.CanRefresh(new Movie()));
        Assert.True(fixture.Service.Order < 0);
        Assert.Equal(ItemUpdateType.MetadataImport,
            await fixture.Service.RefreshMetadata(fixture.Person, options, CancellationToken.None));
        Assert.Null(fixture.Stock.Options);
        Assert.Equal(MetadataRefreshMode.Default, fixture.BookOnly.Options!.MetadataRefreshMode);
        Assert.Equal(MetadataRefreshMode.Default, fixture.BookOnly.Options.ImageRefreshMode);
        Assert.False(fixture.Person.IsLocked);
    }

    [Fact]
    public async Task FullRefreshKeepsApprovedFieldsAndStockRefreshModes()
    {
        var fixture = new RefreshFixture();
        fixture.Credits[Name] = [BaseItemKind.Book];
        fixture.Person.IsLocked = true;
        fixture.Person.Overview = "Reviewed author overview";
        fixture.Person.SetProviderId("Reviewed", "approved-id");
        var searchResult = new RemoteSearchResult();
        var options = new MetadataRefreshOptions(directoryService: null)
        {
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = MetadataRefreshMode.FullRefresh,
            ReplaceAllMetadata = true,
            ReplaceAllImages = true,
            ReplaceImages = [ImageType.Primary],
            RemoveOldMetadata = true,
            SearchResult = searchResult
        };

        await fixture.Service.RefreshMetadata(fixture.Person, options, CancellationToken.None);
        var guarded = Assert.IsType<MetadataRefreshOptions>(fixture.BookOnly.Options);
        Assert.NotSame(options, guarded);
        Assert.Equal(MetadataRefreshMode.FullRefresh, guarded.MetadataRefreshMode);
        Assert.Equal(MetadataRefreshMode.FullRefresh, guarded.ImageRefreshMode);
        Assert.False(guarded.ReplaceAllMetadata);
        Assert.False(guarded.ReplaceAllImages);
        Assert.Empty(guarded.ReplaceImages);
        Assert.False(guarded.RemoveOldMetadata);
        Assert.Null(guarded.SearchResult);
        Assert.True(options.ReplaceAllMetadata);
        Assert.True(options.ReplaceAllImages);
        Assert.True(options.RemoveOldMetadata);
        Assert.Same(searchResult, options.SearchResult);
        Assert.True(fixture.Person.IsLocked);
        Assert.Equal("Reviewed author overview", fixture.Person.Overview);
        Assert.Equal("approved-id", fixture.Person.GetProviderId("Reviewed"));
    }

    [Fact]
    public async Task NewScreenCreditUsingNormalizedAliasImmediatelyRestoresStockRefresh()
    {
        var fixture = new RefreshFixture();
        fixture.Credits[Name] = [BaseItemKind.Book];
        var first = new MetadataRefreshOptions(directoryService: null);
        var next = new MetadataRefreshOptions(directoryService: null) { ReplaceAllImages = true };

        await fixture.Service.RefreshMetadata(fixture.Person, first, CancellationToken.None);
        Assert.NotNull(fixture.BookOnly.Options);
        fixture.Credits[Alias] = [BaseItemKind.Episode];
        await fixture.Service.RefreshMetadata(fixture.Person, next, CancellationToken.None);

        Assert.Same(next, fixture.Stock.Options);
        Assert.NotSame(next, fixture.BookOnly.Options);
    }

    [Fact]
    public async Task UnlinkedAndScreenOnlyPeopleKeepStockOptions()
    {
        var fixture = new RefreshFixture();
        var options = new MetadataRefreshOptions(directoryService: null);

        fixture.Credits[Alias] = [];
        await fixture.Service.RefreshMetadata(fixture.Person, options, CancellationToken.None);
        Assert.Same(options, fixture.Stock.Options);
        Assert.Null(fixture.BookOnly.Options);

        var screenOptions = new MetadataRefreshOptions(directoryService: null);
        fixture.Credits[Name] = [BaseItemKind.Movie];
        await fixture.Service.RefreshMetadata(fixture.Person, screenOptions, CancellationToken.None);
        Assert.Same(screenOptions, fixture.Stock.Options);
        Assert.Null(fixture.BookOnly.Options);
    }

    [Fact]
    public void DisabledExportDoesNotParticipateInDispatch()
    {
        var fixture = new RefreshFixture(enabled: false);
        Assert.False(fixture.Service.CanRefreshPrimary(typeof(Person)));
        Assert.False(fixture.Service.CanRefresh(fixture.Person));
    }

    [Fact]
    public void ProtectedProviderManagerFiltersBothPersonProviderSelectorsOnly()
    {
        var person = new Person { Id = PersonId };
        var movie = new Movie();
        var local = new LocalImage();
        var remote = new NonLocalImage();
        var options = new MetadataRefreshOptions(directoryService: null);
        var libraryOptions = new LibraryOptions();
        var stock = Proxy<IProviderManager>((method, _) => method.Name switch
        {
            nameof(IProviderManager.GetImageProviders) => new IImageProvider[] { local, remote },
            nameof(IProviderManager.GetRefreshProgress) => 35.0,
            _ => throw new InvalidOperationException(method.Name)
        });

        var guard = new BookAuthorProviderManager(stock);
        Assert.Same(local, Assert.Single(guard.GetImageProviders(person, options)));
        person.IsLocked = true;
        Assert.Empty(guard.GetImageProviders(person, options));
        Assert.Equal(new IImageProvider[] { local, remote }, guard.GetImageProviders(movie, options));
        Assert.Empty(guard.GetMetadataProviders<Person>(person, libraryOptions));
        Assert.Empty(guard.GetMetadataProviders<Person>(person, libraryOptions, includeDisabled: true));
        Assert.Equal(35.0, guard.GetRefreshProgress(person.Id));
    }

    private sealed class RefreshFixture
    {
        internal Person Person { get; } = new() { Id = PersonId, Name = Name };
        internal Dictionary<string, BaseItemKind[]> Credits { get; } = new(StringComparer.Ordinal);
        internal RecordingService Stock { get; } = new();
        internal RecordingService BookOnly { get; } = new();
        internal BookAuthorMetadataService Service { get; }

        internal RefreshFixture(bool enabled = true)
        {
            var library = Proxy<ILibraryManager>((method, args) => method.Name switch
            {
                nameof(ILibraryManager.GetPeopleNames) => Credits.Keys.ToArray(),
                nameof(ILibraryManager.GetPersonId) => (string)args[0]! is Name or Alias ? PersonId : Guid.Empty,
                nameof(ILibraryManager.GetItemIds) => Query((InternalItemsQuery)args[0]!),
                _ => throw new InvalidOperationException(method.Name)
            });
            Service = new(library, NullLogger<BookAuthorMetadataService>.Instance, enabled, guard => guard ? BookOnly : Stock);
        }

        private Guid[] Query(InternalItemsQuery query)
        {
            Assert.Null(query.User);
            Assert.True(query.IncludeOwnedItems);
            Assert.False(query.CollapseBoxSetItems);
            Assert.False(query.GroupByPresentationUniqueKey);
            Assert.Empty(query.PersonIds);

            var kinds = Credits.GetValueOrDefault(Assert.IsType<string>(query.Person)) ?? [];
            bool matched = kinds.Any(kind => query.IncludeItemTypes.Length == 0
                ? !query.ExcludeItemTypes.Contains(kind)
                : query.IncludeItemTypes.Contains(kind));
            return matched ? [Guid.NewGuid()] : [];
        }
    }

    private sealed class RecordingService : IMetadataService
    {
        internal MetadataRefreshOptions? Options { get; private set; }
        public int Order => 0;
        public bool CanRefresh(BaseItem item) => item is Person;
        public bool CanRefreshPrimary(Type type) => type == typeof(Person);

        public Task<ItemUpdateType> RefreshMetadata(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        {
            Options = options;
            return Task.FromResult(ItemUpdateType.MetadataImport);
        }
    }

    private sealed class LocalImage : ILocalImageProvider
    {
        public string Name => "fixture local image";
        public bool Supports(BaseItem item) => true;
        public IEnumerable<LocalImageInfo> GetImages(BaseItem item, IDirectoryService directoryService) => [];
    }

    private sealed class NonLocalImage : IImageProvider
    {
        public string Name => "fixture non-local image";
        public bool Supports(BaseItem item) => true;
    }

    private static T Proxy<T>(Func<MethodInfo, object?[], object?> run) where T : class
    {
        T proxy = DispatchProxy.Create<T, SendToKindleControllerTests.StubProxy>();
        ((SendToKindleControllerTests.StubProxy)(object)proxy).Handler = run;
        return proxy;
    }
}
