using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.SendToKindle.Authors;

internal static class BookAuthorIndex
{
    internal static QueryResult<BaseItemDto> FromVisibleWorks(
        ILibraryManager library, BookAuthorViewer viewer, IQueryCollection query, Guid scope, QueryResult<BaseItemDto> native)
    {
        var user = viewer.User;
        Guid.TryParse(query["parentId"].FirstOrDefault(), out var parent);
        Guid.TryParse(query["appearsInItemId"].FirstOrDefault(), out var work);
        Guid[] visibleIds;
        if (parent == Guid.Empty)
        {
            var visible = work == Guid.Empty ? null : library.GetItemById<BaseItem>(work, user);
            visibleIds = visible is Book or AudioBook ? [visible.Id] : [];
        }
        else if (library.GetItemById<Folder>(parent, user) is { } folder)
        {
            var works = folder.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = [BaseItemKind.Book, BaseItemKind.AudioBook],
                Recursive = true,
                CollapseBoxSetItems = false,
                GroupByPresentationUniqueKey = false
            });
            // Authorize the exact work that contributed the credit. A visible film linked
            // to the same person must not make a hidden book's credit visible.
            visibleIds = works.Where(item => item is Book or AudioBook)
                .Where(item => work == Guid.Empty || item.Id == work)
                .Where(item => library.GetItemById<BaseItem>(item.Id, user) is not null)
                .Select(item => item.Id).Distinct().ToArray();
        }
        else
        {
            visibleIds = [];
        }

        if (visibleIds.Length == 0) return new QueryResult<BaseItemDto>(native.StartIndex, 0, []);

        string? search = query["searchTerm"].FirstOrDefault();
        string? prefix = query["nameStartsWith"].FirstOrDefault();
        string? before = query["nameLessThan"].FirstOrDefault();
        string? from = query["nameStartsWithOrGreater"].FirstOrDefault();
        var include = ReadList(query, "personTypes");
        var exclude = ReadList(query, "excludePersonTypes");
        var names = library.GetPeopleByItems(visibleIds).Values.SelectMany(credits => credits)
            .Where(credit => !string.IsNullOrWhiteSpace(credit.Name)
                && (include.Count == 0 || include.Contains(credit.Type.ToString()))
                && !exclude.Contains(credit.Type.ToString()))
            .Select(credit => credit.Name)
            .Where(viewer.CanSeeCredit)
            .Where(name => (string.IsNullOrWhiteSpace(search) || name.Contains(search, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(prefix) || name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(before) || StringComparer.OrdinalIgnoreCase.Compare(name, before) < 0)
                && (string.IsNullOrWhiteSpace(from) || StringComparer.OrdinalIgnoreCase.Compare(name, from) >= 0));

        bool? favorite = bool.TryParse(query["isFavorite"].FirstOrDefault(), out var explicitFavorite)
            ? explicitFavorite
            : ReadList(query, "filters").Contains(nameof(ItemFilter.IsFavorite)) ? true : null;
        if (favorite is not null && user is not null)
        {
            // Keep Jellyfin's exact credited-name favorite semantics. A spelling without
            // its own Person record has no native favorite state.
            var favorites = library.GetPeople(new InternalPeopleQuery { User = user, IsFavorite = favorite })
                .Select(credit => credit.Name).ToHashSet(StringComparer.Ordinal);
            names = names.Where(favorites.Contains);
        }

        var ordered = names.Order(StringComparer.Ordinal).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var page = ordered.Skip(native.StartIndex);
        if (int.TryParse(query["limit"].FirstOrDefault(), out int limit) && limit > 0)
            page = page.Take(limit);

        string? serverId = native.Items.FirstOrDefault()?.ServerId;
        return new QueryResult<BaseItemDto>(native.StartIndex, ordered.Length,
            page.Select(name => BookAuthorDtoFilter.Projection.AuthorIndexEntry(scope, name, serverId)).ToArray());
    }

    private static HashSet<string> ReadList(IQueryCollection query, string name) =>
        (query[name].Count > 1 ? query[name].ToArray() : (query[name].FirstOrDefault() ?? string.Empty).Split(','))
            .Select(value => value?.Trim() ?? string.Empty)
            .Where(value => value.Length > 0 && value.All(char.IsLetterOrDigit))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
