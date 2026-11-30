using MediaBrowser.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SendToKindle.Authors;

/// <summary>Routes Book-only Person refreshes through Jellyfin's local image validation.</summary>
public sealed class BookAuthorMetadataService : IMetadataService
{
    private const string StockAssembly = "MediaBrowser.Providers";
    private const string StockService = "MediaBrowser.Providers.People.PersonMetadataService";

    private readonly ILibraryManager _library;
    private readonly ILogger<BookAuthorMetadataService> _logger;
    private readonly bool _enabled;
    private readonly Lazy<IMetadataService> _stock;
    private readonly Lazy<IMetadataService> _bookOnly;

    public BookAuthorMetadataService(
        IApplicationHost host,
        IServiceProvider services,
        ILibraryManager library,
        IProviderManager providers,
        ILogger<BookAuthorMetadataService> logger)
        : this(library, logger, BookAuthorRegistration.Enabled, CreateStockFactory(host, services, providers))
    {
    }

    internal BookAuthorMetadataService(
        ILibraryManager library,
        ILogger<BookAuthorMetadataService> logger,
        bool enabled,
        Func<bool, IMetadataService> createStock)
    {
        _library = library;
        _logger = logger;
        _enabled = enabled;
        _stock = new Lazy<IMetadataService>(() => createStock(false));
        _bookOnly = new Lazy<IMetadataService>(() => createStock(true));
    }

    // Jellyfin discovers IMetadataService exports and selects the first matching Order.
    public int Order => -1;

    public bool CanRefresh(BaseItem item) => CanRefreshPrimary(item.GetType());

    public bool CanRefreshPrimary(Type type) => _enabled && type == typeof(Person);

    public Task<ItemUpdateType> RefreshMetadata(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_enabled || item is not Person person || !BookAuthorReferences.IsBookOnly(_library, person, cancellationToken))
        {
            return _stock.Value.RefreshMetadata(item, options, cancellationToken);
        }

        // Keep stock modes and saves, including the first-refresh and forced-refresh timestamps.
        // A refresh with no remote replacements must preserve existing reviewed data and images.
        var localOptions = new MetadataRefreshOptions(options)
        {
            ReplaceAllMetadata = false,
            ReplaceAllImages = false,
            ReplaceImages = [],
            RemoveOldMetadata = false,
            SearchResult = null
        };
        _logger.LogInformation(
            "Books to Kindle suppressed remote Person metadata for Book-only Person {PersonId} (metadata {MetadataRefreshMode}, images {ImageRefreshMode})",
            person.Id, options.MetadataRefreshMode, options.ImageRefreshMode);
        return _bookOnly.Value.RefreshMetadata(item, localOptions, cancellationToken);
    }

    private static Func<bool, IMetadataService> CreateStockFactory(
        IApplicationHost host, IServiceProvider services, IProviderManager providers)
    {
        // The built-in provider assembly ships with Jellyfin and is not a plugin NuGet package.
        // Resolve its export after discovery. A missing export fails the refresh while the guard
        // still owns dispatch, so an incompatible host cannot silently enable remote refresh.
        var stockType = new Lazy<Type>(() => host.GetExportTypes<IMetadataService>()
            .SingleOrDefault(type => type.FullName == StockService && type.Assembly.GetName().Name == StockAssembly)
            ?? throw new InvalidOperationException("Book author protection requires Jellyfin's PersonMetadataService export."));

        return bookOnly => (IMetadataService)(bookOnly
            ? ActivatorUtilities.CreateInstance(services, stockType.Value, new BookAuthorProviderManager(providers))
            : ActivatorUtilities.CreateInstance(services, stockType.Value));
    }
}
