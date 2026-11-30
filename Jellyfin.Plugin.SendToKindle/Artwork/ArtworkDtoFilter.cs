using System.Runtime.CompilerServices;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SendToKindle.Artwork;

// DTOs may already contain an encoded portrait preview. Project the response before MVC
// selects its JSON/XML formatter. Never edit Jellyfin's original DTOs or cached session objects.
public sealed class ArtworkDtoFilter(ILibraryManager library, ArtworkRequestAuthority authority, ILogger<ArtworkDtoFilter> logger) : IAsyncResultFilter
{
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult { Value: { } value } result && Projection.Supports(value))
        {
            try
            {
                var http = context.HttpContext;
                var catalog = ArtworkRequestAuthority.GetCatalogAuthority(http);
                var projection = new Projection(library, () => catalog is not null
                    ? Task.FromResult<ArtworkViewer?>(catalog.Viewer)
                    : authority.GetUserViewerAsync(http, allowCookie: false), catalog);
                result.Value = await projection.ApplyAsync(value).ConfigureAwait(false);
                if (projection.Private && catalog is null) ArtworkFilter.ProtectResponse(http);
                if (projection.IncompleteCatalog)
                    context.Result = new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Artwork metadata authorization failed during a {FailureType} operation", ex.GetType().Name);
                ArtworkFilter.ProtectResponse(context.HttpContext);
                context.Result = new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
            }
        }
        await next().ConfigureAwait(false);
    }

    internal sealed class Projection(ILibraryManager library, Func<Task<ArtworkViewer?>> getViewer, CatalogAuthority? catalog = null)
    {
        private readonly Dictionary<(Guid Id, bool Person), bool> _visibility = new();
        private readonly HashSet<Guid> _folders = [];
        private Task<ArtworkViewer?>? _viewer;
        internal bool Private { get; private set; }
        internal bool IncompleteCatalog { get; private set; }

        // MemberwiseClone also preserves fields added by Jellyfin. Copy the nested mutable
        // dictionaries/arrays explicitly below before changing any of them.
        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "MemberwiseClone")]
        private static extern object ShallowCopy(object source);
        private static T Copy<T>(T source) where T : class => (T)ShallowCopy(source);

        internal static bool Supports(object value) => value is BaseItemDto or QueryResult<BaseItemDto> or IEnumerable<BaseItemDto>
            or IEnumerable<RecommendationDto> or SearchHintResult or IEnumerable<SessionInfoDto> or AuthenticationResult
            or TimerInfoDto or QueryResult<TimerInfoDto>;

        internal async Task<object> ApplyAsync(object value)
        {
            switch (value)
            {
                case BaseItemDto item: return await Item(item).ConfigureAwait(false);
                case QueryResult<BaseItemDto> items when catalog?.Page is { } page:
                    return await ScopedPage(items, page).ConfigureAwait(false);
                case QueryResult<BaseItemDto> items: return new QueryResult<BaseItemDto>(items.StartIndex, items.TotalRecordCount,
                    await Map(items.Items, Item).ConfigureAwait(false));
                case IEnumerable<BaseItemDto> items: return await Map(items, Item).ConfigureAwait(false);
                case IEnumerable<RecommendationDto> groups:
                    return await Map(groups, async group =>
                    {
                        var copy = Copy(group);
                        copy.Items = await Map(group.Items, Item).ConfigureAwait(false);
                        return copy;
                    }).ConfigureAwait(false);
                case SearchHintResult hints:
                    return new SearchHintResult(await Map(hints.SearchHints, Hint).ConfigureAwait(false), hints.TotalRecordCount);
                case IEnumerable<SessionInfoDto> sessionList: return await Map(sessionList, Session).ConfigureAwait(false);
                case AuthenticationResult auth when auth.SessionInfo is not null:
                    var safe = Copy(auth);
                    safe.SessionInfo = await Session(auth.SessionInfo).ConfigureAwait(false);
                    return safe;
                case TimerInfoDto timer: return await Timer(timer).ConfigureAwait(false);
                case QueryResult<TimerInfoDto> timers: return new QueryResult<TimerInfoDto>(timers.StartIndex, timers.TotalRecordCount,
                    await Map(timers.Items, Timer).ConfigureAwait(false));
                default: return value;
            }
        }

        private static async Task<T[]> Map<T>(IEnumerable<T> values, Func<T, Task<T>> map)
        {
            var projected = new List<T>();
            foreach (var item in values) projected.Add(await map(item).ConfigureAwait(false));
            return projected.ToArray();
        }

        private async Task<QueryResult<BaseItemDto>> ScopedPage(QueryResult<BaseItemDto> items, ScopedCatalogPage page)
        {
            if (items.StartIndex != 0 || items.Items.Count != items.TotalRecordCount
                || items.Items.Count > ScopedCatalogPage.MaxCandidates)
            {
                IncompleteCatalog = true;
                return new QueryResult<BaseItemDto>();
            }

            var allowed = new List<BaseItemDto>();
            foreach (var item in items.Items)
            {
                if (await Visible(item.Id, item.Type == BaseItemKind.Person).ConfigureAwait(false) || CanRetainFolder(item))
                    allowed.Add(item);
            }

            IEnumerable<BaseItemDto> result = allowed.Skip(page.StartIndex);
            if (page.Limit is { } limit) result = result.Take(limit);
            var projected = await Map(result, Item).ConfigureAwait(false);
            return new QueryResult<BaseItemDto>(page.StartIndex, page.ReportTotal ? allowed.Count : projected.Length, projected);
        }

        private bool CanRetainFolder(BaseItemDto item) =>
            _folders.Contains(item.Id) && item.Type is not (BaseItemKind.Person or BaseItemKind.Book or BaseItemKind.AudioBook);

        private async Task<bool> Visible(Guid id, bool person = false)
        {
            if (_visibility.TryGetValue((id, person), out var visible)) return visible;
            var actor = catalog?.Viewer.User;
            var item = id == Guid.Empty ? null : actor is null ? library.GetItemById(id) : library.GetItemById<BaseItem>(id, actor);
            if (item is Folder) _folders.Add(id);
            var target = ArtworkTarget.Resolve(library, person && item is not Person ? null : item);
            if (target.Scope == ArtworkScope.Public) visible = true;
            else
            {
                Private = true;
                _viewer ??= getViewer();
                var viewer = await _viewer.ConfigureAwait(false);
                visible = actor is not null && target.Scope == ArtworkScope.Book
                    || viewer?.CanSee(library, target) == true;
            }

            _visibility[(id, person)] = visible;
            return visible;
        }

        private static BaseItemDto WithoutArtwork(BaseItemDto original)
        {
            // Jellyfin already authorized this folder's metadata. Its generated cover can still be unsafe.
            // Keep collection navigation, server identity, counts and media fields, while removing every
            // 12.4 DTO image carrier. Session summaries apply their own recipient check before calling Item.
            var copy = Copy(original);
            copy.ImageTags = [];
            copy.ImageBlurHashes = [];
            copy.ScreenshotImageTags = copy.BackdropImageTags = copy.ParentBackdropImageTags = [];
            copy.ParentLogoItemId = copy.ParentArtItemId = copy.ParentThumbItemId = null;
            copy.ParentPrimaryImageItemId = copy.ParentBackdropItemId = null;
            copy.ParentLogoImageTag = copy.ParentArtImageTag = copy.ParentThumbImageTag = copy.ParentPrimaryImageTag = null;
            copy.SeriesPrimaryImageTag = copy.SeriesThumbImageTag = copy.AlbumPrimaryImageTag = copy.ChannelPrimaryImageTag = null;
            copy.PrimaryImageAspectRatio = null;
            copy.ImageOrientation = null;
            copy.Trickplay = null;
            if (original.Chapters is not null) copy.Chapters = original.Chapters.Select(chapter =>
                new ChapterInfo { Name = chapter.Name, StartPositionTicks = chapter.StartPositionTicks }).ToList();
            if (original.People is not null) copy.People = original.People.Select(credit =>
                new BaseItemPerson { Id = credit.Id, Name = credit.Name, Type = credit.Type, Role = credit.Role }).ToArray();
            if (original.CurrentProgram is { } program) copy.CurrentProgram = WithoutArtwork(program);
            return copy;
        }

        private async Task<BaseItemDto> Item(BaseItemDto original)
        {
            if (!await Visible(original.Id, original.Type == BaseItemKind.Person).ConfigureAwait(false))
            {
                if (CanRetainFolder(original))
                    return WithoutArtwork(original);
                // Preserve an existing visible credit identity. The original may contain biography, IDs, external links,
                // artwork or inherited preview fields. Only these public identity fields survive.
                return new BaseItemDto { Id = original.Id, Name = original.Name, Type = original.Type, IsFolder = original.IsFolder };
            }

            var output = original;
            if (original.CurrentProgram is { } program)
            {
                output = Copy(original);
                output.CurrentProgram = await Item(program).ConfigureAwait(false);
            }
            HashSet<string> deniedTags = new(StringComparer.OrdinalIgnoreCase);
            // A public item can inherit a private folder's image. Jellyfin puts its tag and small preview in the child's DTO.
            async Task FilterReference(Guid? owner, string[]? tags, Action<BaseItemDto> clear)
            {
                if (!owner.HasValue || tags is not { Length: > 0 } || await Visible(owner.Value).ConfigureAwait(false)) return;
                if (ReferenceEquals(original, output)) output = Copy(original);
                deniedTags.UnionWith(tags);
                clear(output);
            }
            if (original.ParentPrimaryImageTag is { } primary) await FilterReference(original.ParentPrimaryImageItemId, [primary],
                dto => { dto.ParentPrimaryImageItemId = null; dto.ParentPrimaryImageTag = null; }).ConfigureAwait(false);
            if (original.ParentArtImageTag is { } art) await FilterReference(original.ParentArtItemId, [art],
                dto => { dto.ParentArtItemId = null; dto.ParentArtImageTag = null; }).ConfigureAwait(false);
            if (original.ParentLogoImageTag is { } logo) await FilterReference(original.ParentLogoItemId, [logo],
                dto => { dto.ParentLogoItemId = null; dto.ParentLogoImageTag = null; }).ConfigureAwait(false);
            if (original.ParentThumbImageTag is { } thumb) await FilterReference(original.ParentThumbItemId, [thumb],
                dto => { dto.ParentThumbItemId = null; dto.ParentThumbImageTag = null; }).ConfigureAwait(false);
            await FilterReference(original.ParentBackdropItemId, original.ParentBackdropImageTags,
                dto => { dto.ParentBackdropItemId = null; dto.ParentBackdropImageTags = []; }).ConfigureAwait(false);
            if (original.AlbumPrimaryImageTag is { } album) await FilterReference(original.AlbumId, [album],
                dto => dto.AlbumPrimaryImageTag = null).ConfigureAwait(false);
            if (original.SeriesPrimaryImageTag is { } series) await FilterReference(original.SeriesId, [series],
                dto => dto.SeriesPrimaryImageTag = null).ConfigureAwait(false);
            if (original.SeriesThumbImageTag is { } seriesThumb) await FilterReference(original.SeriesId, [seriesThumb],
                dto => dto.SeriesThumbImageTag = null).ConfigureAwait(false);
            if (original.ChannelPrimaryImageTag is { } channel) await FilterReference(original.ChannelId, [channel],
                dto => dto.ChannelPrimaryImageTag = null).ConfigureAwait(false);
            var credits = original.People ?? [];
            for (int i = 0; i < credits.Length; i++)
            {
                var credit = credits[i];
                if (string.IsNullOrEmpty(credit.PrimaryImageTag) && credit.ImageBlurHashes is not { Count: > 0 }) continue;
                if (await Visible(credit.Id, person: true).ConfigureAwait(false)) continue;
                if (ReferenceEquals(output, original)) output = Copy(original);
                if (ReferenceEquals(output.People, credits)) output.People = (BaseItemPerson[])credits.Clone();
                if (credit.PrimaryImageTag is { Length: > 0 } tag) deniedTags.Add(tag);
                if (credit.ImageBlurHashes is { } hashes)
                    foreach (var map in hashes.Values) deniedTags.UnionWith(map.Keys);
                output.People[i] = new BaseItemPerson { Id = credit.Id, Name = credit.Name, Role = credit.Role, Type = credit.Type };
            }

            // DtoService.GetTagAndFillBlurhash writes each portrait to the enclosing movie too.
            if (deniedTags.Count > 0 && original.ImageBlurHashes is { } parentHashes)
                output.ImageBlurHashes = parentHashes.ToDictionary(pair => pair.Key, pair => pair.Value
                    .Where(entry => !deniedTags.Contains(entry.Key)).ToDictionary(entry => entry.Key, entry => entry.Value));
            return output;
        }

        private async Task<SearchHint> Hint(SearchHint hint)
        {
            if (await Visible(hint.Id, hint.Type == BaseItemKind.Person).ConfigureAwait(false)) return hint;
            var copy = Copy(hint);
            copy.PrimaryImageTag = copy.ThumbImageTag = copy.BackdropImageTag = null;
            copy.ThumbImageItemId = copy.BackdropImageItemId = null;
            copy.PrimaryImageAspectRatio = null;
            return copy;
        }

        private async Task<SessionInfoDto> Session(SessionInfoDto session)
        {
            if (session.NowPlayingItem is null && session.NowViewingItem is null) return session;
            var copy = Copy(session);
            if (session.NowPlayingItem is { } playing) copy.NowPlayingItem = await Visible(playing.Id).ConfigureAwait(false)
                ? await Item(playing).ConfigureAwait(false) : null;
            if (session.NowViewingItem is { } viewing) copy.NowViewingItem = await Visible(viewing.Id).ConfigureAwait(false)
                ? await Item(viewing).ConfigureAwait(false) : null;
            return copy;
        }

        private async Task<TimerInfoDto> Timer(TimerInfoDto timer)
        {
            if (timer.ProgramInfo is null) return timer;
            var copy = Copy(timer);
            copy.ProgramInfo = await Item(timer.ProgramInfo).ConfigureAwait(false);
            return copy;
        }
    }
}
