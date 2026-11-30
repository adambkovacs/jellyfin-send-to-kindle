using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.SendToKindle.Artwork;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.SendToKindle.Authors;

// Project only the response. Jellyfin shares item and session DTOs between recipients.
public sealed class BookAuthorDtoFilter(ILibraryManager library, IUserManager? users = null, ArtworkRequestAuthority? authority = null) : IAsyncResultFilter
{
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: { } value } result)
        {
            var http = context.HttpContext;
            var catalog = ArtworkRequestAuthority.GetCatalogAuthority(http);
            var query = catalog?.OriginalQuery ?? http.Request.Query;
            var scopeId = value is QueryResult<BaseItemDto>
                && context.ActionDescriptor is ControllerActionDescriptor { ControllerName: "Persons", ActionName: "GetPersons" }
                ? BooksScope(query)
                : Guid.Empty;

            // When U7 is enabled the resource filter established authority and retained the original paging.
            // Author-only deployments do not install that filter.
            var apiKeyViewer = catalog?.Viewer;
            if (catalog is null && authority is not null && ArtworkRequestAuthority.IsApiKey(http)
                && ArtworkRequestAuthority.IsCatalogRead(http.Request, context.ActionDescriptor))
                apiKeyViewer = await authority.GetApiKeyViewerAsync(http, context.RouteData).ConfigureAwait(false);

            BookAuthorViewer? ResolveViewer() => BookAuthorViewer.Resolve(library, users, http, context.RouteData, apiKeyViewer);

            if (scopeId != Guid.Empty && value is QueryResult<BaseItemDto> native)
            {
                var viewer = ResolveViewer();
                ArtworkFilter.ProtectResponse(http);
                result.Value = viewer is null
                    ? new QueryResult<BaseItemDto>(native.StartIndex, 0, [])
                    : BookAuthorIndex.FromVisibleWorks(library, viewer, query, scopeId, native);
            }
            else
                result.Value = new Projection(library, ResolveViewer).Apply(value);
        }

        await next().ConfigureAwait(false);
    }

    internal Guid BooksScope(IQueryCollection query)
    {
        if (Guid.TryParse(query["appearsInItemId"].FirstOrDefault(), out var workId) && workId != Guid.Empty
            && IsBook(library.GetItemById(workId)?.GetBaseItemKind()))
            return workId;

        if (Guid.TryParse(query["parentId"].FirstOrDefault(), out var parentId) && parentId != Guid.Empty
            && library.GetItemById(parentId) is Folder parent
            && (parent is IHasCollectionType { CollectionType: CollectionType.books } || library.GetContentType(parent) == CollectionType.books))
            return parentId;

        return Guid.Empty;
    }

    private static bool IsBook(BaseItemKind? type) => type is BaseItemKind.Book or BaseItemKind.AudioBook;

    internal sealed class Projection(ILibraryManager library, Func<BookAuthorViewer?>? resolveViewer = null)
    {
        private readonly Lazy<BookAuthorViewer?> _viewer = new(resolveViewer ?? (() => null));
        internal const string DisplayIdPrefix = "ea78a472-a90f-4b00";

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "MemberwiseClone")]
        private static extern object ShallowCopy(object source);
        private static T Copy<T>(T source) where T : class => (T)ShallowCopy(source);

        internal object Apply(object value)
        {
            return value switch
            {
                BaseItemDto item => Item(item),
                QueryResult<BaseItemDto> items => Query(items, item => Item(item)),
                IEnumerable<BaseItemDto> items => items.Select(item => Item(item)).ToArray(),
                IEnumerable<RecommendationDto> groups => groups.Select(group =>
                {
                    var copy = Copy(group);
                    copy.Items = group.Items.Select(item => Item(item)).ToArray();
                    return copy;
                }).ToArray(),
                SessionInfoDto session => Session(session),
                IEnumerable<SessionInfoDto> sessions => sessions.Select(Session).ToArray(),
                AuthenticationResult { SessionInfo: { } session } auth => Authentication(auth, session),
                TimerInfoDto timer => Timer(timer),
                QueryResult<TimerInfoDto> timers => Query(timers, Timer),
                _ => value
            };
        }

        private static QueryResult<T> Query<T>(QueryResult<T> original, Func<T, T> project)
        {
            var copy = Copy(original);
            copy.Items = original.Items.Select(project).ToArray();
            return copy;
        }

        private AuthenticationResult Authentication(AuthenticationResult original, SessionInfoDto session)
        {
            var safe = Session(session);
            if (ReferenceEquals(safe, session)) return original;
            var copy = Copy(original);
            copy.SessionInfo = safe;
            return copy;
        }

        internal SessionInfoDto Session(SessionInfoDto original)
        {
            // Playback reports can supply their own DTO. Resolve the library type for session credits.
            var playing = original.NowPlayingItem is { } playingItem ? Item(playingItem, session: true) : null;
            var viewing = original.NowViewingItem is { } viewingItem ? Item(viewingItem, session: true) : null;
            if (ReferenceEquals(playing, original.NowPlayingItem) && ReferenceEquals(viewing, original.NowViewingItem))
                return original;

            var copy = Copy(original);
            copy.NowPlayingItem = playing;
            copy.NowViewingItem = viewing;
            return copy;
        }

        private TimerInfoDto Timer(TimerInfoDto original)
        {
            if (original.ProgramInfo is not { } program) return original;
            var safe = Item(program);
            if (ReferenceEquals(safe, program)) return original;
            var copy = Copy(original);
            copy.ProgramInfo = safe;
            return copy;
        }

        // Stable keys group multiple roles for the same credited name on one work. The
        // scope keeps the display key unrelated to every global Jellyfin Person record.
        private static Guid DisplayId(Guid scope, string name)
        {
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{scope:N}/{name}")));
            return Guid.ParseExact($"{DisplayIdPrefix}-{hash[..4]}-{hash[4..16]}", "D");
        }

        internal static BaseItemDto AuthorIndexEntry(Guid scope, string name, string? serverId) => new()
        {
            Id = DisplayId(scope, name),
            Name = name,
            Type = BaseItemKind.Person,
            ServerId = serverId
        };

        private static BaseItemPerson SafeCredit(Guid workId, string name, PersonKind type, string? role) => new()
        {
            Id = DisplayId(workId, name),
            Name = name,
            Type = type,
            Role = role
        };

        private BaseItemPerson[] RecoverVisibleCredits(BaseItem work)
        {
            var viewer = _viewer.Value;
            if (viewer is null || (viewer.User is { } user && library.GetItemById<BaseItem>(work.Id, user) is null))
                return [];

            return library.GetPeople(work).Where(credit => viewer.CanSeeCredit(credit.Name))
                .OrderBy(credit => credit.SortOrder ?? int.MaxValue)
                .Select(credit => SafeCredit(work.Id, credit.Name, credit.Type, credit.Role)).ToArray();
        }

        private BaseItemDto Item(BaseItemDto original, bool session = false)
        {
            var program = original.CurrentProgram is { } nested ? Item(nested, session) : null;
            var output = original;
            if (!ReferenceEquals(program, original.CurrentProgram))
            {
                output = Copy(original);
                output.CurrentProgram = program;
            }

            // Jellyfin uses null when People was omitted. A privacy-denied DTO has null
            // too. Empty is an explicit People result and can be missing work aliases.
            if (original.Id == Guid.Empty || original.People is not { } credits || (session && credits.Length == 0))
                return output;
            var work = library.GetItemById(original.Id);
            if (work is null || !IsBook(work.GetBaseItemKind())) return output;

            if (ReferenceEquals(output, original)) output = Copy(original);
            // Session credits may be supplied by a client. Sanitize them without revealing
            // stored data based on a client-supplied item ID. MVC book DTOs are server-built.
            output.People = session
                ? credits.Select(credit => SafeCredit(work.Id, credit.Name, credit.Type, credit.Role)).ToArray()
                : RecoverVisibleCredits(work);

            // DtoService also inserts portrait previews into the item's top-level blurhash map.
            if (original.ImageBlurHashes is { Count: > 0 } hashes)
            {
                HashSet<string> portraitTags = new(StringComparer.OrdinalIgnoreCase);
                foreach (var credit in credits)
                {
                    if (credit.PrimaryImageTag is { Length: > 0 } tag) portraitTags.Add(tag);
                    if (credit.ImageBlurHashes is { } portraits)
                        foreach (var map in portraits.Values) portraitTags.UnionWith(map.Keys);
                }

                if (portraitTags.Count > 0)
                    output.ImageBlurHashes = hashes.ToDictionary(pair => pair.Key, pair => pair.Value
                        .Where(entry => !portraitTags.Contains(entry.Key)).ToDictionary());
            }

            return output;
        }
    }
}
