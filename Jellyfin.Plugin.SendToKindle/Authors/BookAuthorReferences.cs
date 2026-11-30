using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.SendToKindle.Authors;

internal static class BookAuthorReferences
{
    internal static bool IsBookOnly(ILibraryManager library, Person person, CancellationToken cancellationToken)
    {
        if (person.Id == Guid.Empty)
        {
            return false;
        }

        // Most Person refreshes are for screen or music credits. Skip the full alias
        // enumeration when the current name already proves a non-Book relationship.
        if (!string.IsNullOrWhiteSpace(person.Name) && library.GetPersonId(person.Name) == person.Id
            && HasCredit(library, person.Name, book: false))
        {
            return false;
        }

        // The PersonIds item query joins on the Person row's display name. Credits are
        // committed earlier in a scan, and several distinct names can resolve to the
        // same Person ID. Resolve each credit name with Jellyfin's own ID function.
        bool hasBook = false;
        foreach (string name in library.GetPeopleNames(new InternalPeopleQuery()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(name) || library.GetPersonId(name) != person.Id)
            {
                continue;
            }

            if (HasCredit(library, name, book: false))
            {
                return false;
            }

            hasBook |= HasCredit(library, name, book: true);
        }

        return hasBook;
    }

    private static bool HasCredit(ILibraryManager library, string name, bool book)
    {
        BaseItemKind[] bookKinds = [BaseItemKind.Book, BaseItemKind.AudioBook];
        return library.GetItemIds(new InternalItemsQuery
        {
            Person = name,
            IncludeItemTypes = book ? bookKinds : [],
            ExcludeItemTypes = book ? [] : bookKinds,
            IncludeOwnedItems = true,
            Recursive = true,
            GroupByPresentationUniqueKey = false,
            CollapseBoxSetItems = false,
            EnableTotalRecordCount = false,
            Limit = 1
        }).Count != 0;
    }
}
