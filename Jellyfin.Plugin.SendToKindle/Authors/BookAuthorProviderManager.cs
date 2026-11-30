using Jellyfin.Data.Events;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;

namespace Jellyfin.Plugin.SendToKindle.Authors;

// Injected only into the stock service instance for Book-only Person refreshes.
internal sealed class BookAuthorProviderManager(IProviderManager stock) : IProviderManager
{
    // Local metadata providers can return remote artwork URLs. Keep the stock local
    // image validation pass and suppress metadata readers for this Person refresh.
    public IEnumerable<IMetadataProvider<T>> GetMetadataProviders<T>(BaseItem item, LibraryOptions options)
        where T : BaseItem =>
        item is Person ? [] : stock.GetMetadataProviders<T>(item, options);

    public IEnumerable<IMetadataProvider<T>> GetMetadataProviders<T>(BaseItem item, LibraryOptions options, bool includeDisabled)
        where T : BaseItem =>
        item is Person ? [] : stock.GetMetadataProviders<T>(item, options, includeDisabled);

    public IEnumerable<IImageProvider> GetImageProviders(BaseItem item, ImageRefreshOptions options)
    {
        if (item is not Person)
        {
            return stock.GetImageProviders(item, options);
        }

        // Stock still validates attached image paths. Do not attach a different
        // image file to a locked Person whose portrait was reviewed manually.
        return item.IsLocked ? [] : stock.GetImageProviders(item, options).OfType<ILocalImageProvider>();
    }

    public event EventHandler<GenericEventArgs<BaseItem>> RefreshStarted
    {
        add => stock.RefreshStarted += value;
        remove => stock.RefreshStarted -= value;
    }

    public event EventHandler<GenericEventArgs<BaseItem>> RefreshCompleted
    {
        add => stock.RefreshCompleted += value;
        remove => stock.RefreshCompleted -= value;
    }

    public event EventHandler<GenericEventArgs<Tuple<BaseItem, double>>> RefreshProgress
    {
        add => stock.RefreshProgress += value;
        remove => stock.RefreshProgress -= value;
    }

    public void QueueRefresh(Guid itemId, MetadataRefreshOptions options, RefreshPriority priority) =>
        stock.QueueRefresh(itemId, options, priority);

    public Task RefreshFullItem(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken) =>
        stock.RefreshFullItem(item, options, cancellationToken);

    public Task<ItemUpdateType> RefreshSingleItem(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken) =>
        stock.RefreshSingleItem(item, options, cancellationToken);

    public Task SaveImage(BaseItem item, string url, ImageType type, int? imageIndex, CancellationToken cancellationToken) =>
        stock.SaveImage(item, url, type, imageIndex, cancellationToken);

    public Task SaveImage(BaseItem item, Stream source, string mimeType, ImageType type, int? imageIndex, CancellationToken cancellationToken) =>
        stock.SaveImage(item, source, mimeType, type, imageIndex, cancellationToken);

    public Task SaveImage(BaseItem item, string source, string mimeType, ImageType type, int? imageIndex,
        bool? saveLocallyWithMedia, CancellationToken cancellationToken) =>
        stock.SaveImage(item, source, mimeType, type, imageIndex, saveLocallyWithMedia, cancellationToken);

    public Task SaveImage(Stream source, string mimeType, string path) =>
        stock.SaveImage(source, mimeType, path);

    public void AddParts(IEnumerable<IImageProvider> imageProviders, IEnumerable<IMetadataService> metadataServices,
        IEnumerable<IMetadataProvider> metadataProviders, IEnumerable<IMetadataSaver> metadataSavers,
        IEnumerable<IExternalId> externalIds, IEnumerable<IExternalUrlProvider> externalUrlProviders) =>
        stock.AddParts(imageProviders, metadataServices, metadataProviders, metadataSavers, externalIds, externalUrlProviders);

    public Task<IEnumerable<RemoteImageInfo>> GetAvailableRemoteImages(BaseItem item, RemoteImageQuery query, CancellationToken cancellationToken) =>
        stock.GetAvailableRemoteImages(item, query, cancellationToken);

    public IEnumerable<ImageProviderInfo> GetRemoteImageProviderInfo(BaseItem item) =>
        stock.GetRemoteImageProviderInfo(item);

    public IEnumerable<IMetadataSaver> GetMetadataSavers(BaseItem item, LibraryOptions options) =>
        stock.GetMetadataSavers(item, options);

    public MetadataPluginSummary[] GetAllMetadataPlugins() => stock.GetAllMetadataPlugins();

    public IEnumerable<ExternalUrl> GetExternalUrls(BaseItem item) => stock.GetExternalUrls(item);

    public IEnumerable<ExternalIdInfo> GetExternalIdInfos(IHasProviderIds item) => stock.GetExternalIdInfos(item);

    public Task SaveMetadataAsync(BaseItem item, ItemUpdateType updateType) =>
        stock.SaveMetadataAsync(item, updateType);

    public Task SaveMetadataAsync(BaseItem item, ItemUpdateType updateType, IEnumerable<string> savers) =>
        stock.SaveMetadataAsync(item, updateType, savers);

    public MetadataOptions GetMetadataOptions(BaseItem item) => stock.GetMetadataOptions(item);

    public Task<IEnumerable<RemoteSearchResult>> GetRemoteSearchResults<TItemType, TLookupType>(
        RemoteSearchQuery<TLookupType> searchInfo, CancellationToken cancellationToken)
        where TItemType : BaseItem, new()
        where TLookupType : ItemLookupInfo =>
        stock.GetRemoteSearchResults<TItemType, TLookupType>(searchInfo, cancellationToken);

    public HashSet<Guid> GetRefreshQueue() => stock.GetRefreshQueue();

    public void OnRefreshStart(BaseItem item) => stock.OnRefreshStart(item);

    public void OnRefreshProgress(BaseItem item, double progress) => stock.OnRefreshProgress(item, progress);

    public void OnRefreshComplete(BaseItem item) => stock.OnRefreshComplete(item);

    public double? GetRefreshProgress(Guid id) => stock.GetRefreshProgress(id);
}
