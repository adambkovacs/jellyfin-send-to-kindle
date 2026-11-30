using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SendToKindle.Tests.ArtworkFixture;

// Mimics Jellyfin's image response after MVC dispatch, including its public validators.
[ApiController]
public sealed class ImageController : ControllerBase
{
    [HttpGet("probe/Items/{itemId}/Images/{imageType}/{imageIndex}")]
    [HttpHead("probe/Items/{itemId}/Images/{imageType}/{imageIndex}")]
    public IActionResult GetItemImageByIndex(Guid itemId, string imageType, int imageIndex)
    {
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        Response.Headers.Age = "500";
        Response.Headers.LastModified = "Fri, 27 Nov 2026 00:00:00 GMT";
        Response.Headers.ETag = "\"fixture\"";
        return Request.Headers.ContainsKey("If-None-Match") ? StatusCode(304) : Ok();
    }
}

public sealed record PreviewFixture(MediaBrowser.Model.Dto.BaseItemDto Person, MediaBrowser.Model.Dto.BaseItemDto Movie, IReadOnlyList<MediaBrowser.Model.Dto.BaseItemDto> Books);

[ApiController]
public sealed class PreviewController(PreviewFixture data) : ControllerBase
{
    [HttpGet("probe/Persons")]
    public MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto> GetPersons() => new([data.Person]);

    [HttpGet("probe/Movie")]
    public MediaBrowser.Model.Dto.BaseItemDto GetMovie() => data.Movie;

    [HttpGet("probe/Sessions")]
    public IReadOnlyList<MediaBrowser.Model.Dto.SessionInfoDto> GetSessions() => [new() { NowPlayingItem = data.Movie }];

    [HttpGet("probe/BookSessions")]
    public IEnumerable<MediaBrowser.Model.Dto.SessionInfoDto> GetBookSessions() => data.Books.Select(book => new MediaBrowser.Model.Dto.SessionInfoDto
    {
        NowPlayingItem = book, NowViewingItem = book
    });

    [HttpGet("probe/Hints")]
    public MediaBrowser.Model.Search.SearchHintResult GetHints() => new([new()
    {
        Type = Jellyfin.Data.Enums.BaseItemKind.Person, Id = data.Person.Id, Name = data.Person.Name,
        PrimaryImageTag = "private-portrait-tag"
    }], 1);
}

public sealed record NativeCatalog(Func<Guid?, int?, int?, bool, MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>> Read);

[ApiController]
public sealed class ItemsController(NativeCatalog catalog) : ControllerBase
{
    [HttpGet("probe/native-items")]
    public MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto> GetItems(
        [FromQuery] Guid? userId, [FromQuery] int? startIndex, [FromQuery] int? limit, [FromQuery] bool enableTotalRecordCount = true)
        => catalog.Read(userId, startIndex, limit, enableTotalRecordCount);
}
