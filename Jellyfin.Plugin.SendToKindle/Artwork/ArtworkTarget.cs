using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.SendToKindle.Artwork;

internal enum ArtworkScope { Public, Book, Item, Person, Folder, Unresolved }
internal sealed record ArtworkTarget(ArtworkScope Scope, Guid Id, IReadOnlyList<Guid> Books)
{
    private const int RelationLimit = 256;
    internal static readonly ArtworkTarget Unknown = new(ArtworkScope.Unresolved, Guid.Empty, []);

    private static InternalItemsQuery BookQuery() => new()
    {
        IncludeItemTypes = [BaseItemKind.Book, BaseItemKind.AudioBook],
        GroupByPresentationUniqueKey = false,
        CollapseBoxSetItems = false,
        Recursive = true,
        EnableTotalRecordCount = false,
        Limit = RelationLimit + 1
    };

    internal static ArtworkTarget Resolve(ILibraryManager library, BaseItem? item)
    {
        if (item is null || item.Id == Guid.Empty) return Unknown;
        var kind = item.GetBaseItemKind();
        if (kind is BaseItemKind.Book or BaseItemKind.AudioBook) return new(ArtworkScope.Book, item.Id, []);
        if (item is Person)
        {
            var query = BookQuery();
            query.PersonIds = [item.Id];
            var books = library.GetItemIds(query);
            return new(books.Count > 0 ? ArtworkScope.Person : ArtworkScope.Public, item.Id, books);
        }

        CollectionType? view = (item as IHasCollectionType)?.CollectionType;
        if (view is CollectionType.movies or CollectionType.tvshows) return new(ArtworkScope.Public, item.Id, []);
        var parents = library.GetCollectionFolders(item).OfType<IHasCollectionType>().Select(parent => parent.CollectionType).ToList();
        bool booksLibrary = view == CollectionType.books || parents.Contains(CollectionType.books);
        bool moviesOrTv = parents.Count > 0 && parents.All(parent => parent is CollectionType.movies or CollectionType.tvshows);
        // Playlists and collections can link media from several libraries. Verify each member before serving a collage.
        if (!booksLibrary && kind is BaseItemKind.BoxSet or BaseItemKind.Playlist && item is Folder linked
            && linked.LinkedChildrenLoaded && linked.LinkedChildren.Length is > 0 and <= RelationLimit
            && linked.LinkedChildren.All(child => child.ItemId is Guid id && library.GetItemById(id) is { } member
                && member.GetBaseItemKind() is BaseItemKind.Movie or BaseItemKind.Series or BaseItemKind.Season
                    or BaseItemKind.Episode or BaseItemKind.Audio or BaseItemKind.MusicAlbum or BaseItemKind.MusicArtist
                    or BaseItemKind.MusicGenre or BaseItemKind.MusicVideo or BaseItemKind.Photo or BaseItemKind.PhotoAlbum
                && Resolve(library, member).Scope == ArtworkScope.Public))
            return new(ArtworkScope.Public, item.Id, []);
        if (item is Folder folder && (booksLibrary || kind is BaseItemKind.Folder or BaseItemKind.CollectionFolder))
        {
            // Use the same virtual folder's query mechanism used to construct its generated image.
            var books = folder.GetItemList(BookQuery()).Select(book => book.Id).ToArray();
            if (books.Length > 0) return new(ArtworkScope.Folder, item.Id, books);
            if (booksLibrary) return Unknown;
            if (moviesOrTv) return new(ArtworkScope.Public, item.Id, []);
            if (view is null) return Unknown;
        }

        if (booksLibrary) return new(ArtworkScope.Item, item.Id, []);
        return kind switch
        {
            BaseItemKind.Movie or BaseItemKind.Series or BaseItemKind.Season or BaseItemKind.Episode
            or BaseItemKind.Trailer or BaseItemKind.Video or BaseItemKind.MusicVideo
            or BaseItemKind.Audio or BaseItemKind.MusicAlbum or BaseItemKind.MusicArtist or BaseItemKind.MusicGenre
            or BaseItemKind.Photo or BaseItemKind.PhotoAlbum or BaseItemKind.Studio or BaseItemKind.Genre
            or BaseItemKind.TvChannel or BaseItemKind.TvProgram or BaseItemKind.LiveTvChannel
            or BaseItemKind.LiveTvProgram or BaseItemKind.Recording => new(ArtworkScope.Public, item.Id, []),
            // A virtual view or collection can contain linked material outside its physical parent hierarchy.
            // Its stored collage has no source item IDs. Only known typed, non-Books views can be public.
            BaseItemKind.CollectionFolder or BaseItemKind.UserView when view is CollectionType.music
                or CollectionType.musicvideos or CollectionType.photos or CollectionType.homevideos => new(ArtworkScope.Public, item.Id, []),
            _ => Unknown
        };
    }

    internal bool Visible(ILibraryManager library, User user)
    {
        // Match UserLibraryController.GetItem, including standalone parent visibility and library selection.
        if (Scope == ArtworkScope.Unresolved || library.GetItemById<BaseItem>(Id, user) is null) return false;
        bool VisibleBook(Guid id) => library.GetItemById<BaseItem>(id, user)?.GetBaseItemKind() is BaseItemKind.Book or BaseItemKind.AudioBook;
        return Scope switch
        {
            ArtworkScope.Book or ArtworkScope.Item => true,
            ArtworkScope.Person => Books.Take(RelationLimit).Any(VisibleBook),
            // Collages may contain any child. Withhold when one is hidden or the enumeration was capped.
            ArtworkScope.Folder => Books.Count is > 0 and <= RelationLimit && Books.All(VisibleBook),
            _ => false
        };
    }
}
