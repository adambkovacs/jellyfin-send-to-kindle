using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SendToKindle.Delivery;
using Jellyfin.Plugin.SendToKindle.LibraryManagement;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SendToKindle.Controllers;

[ApiController]
[Route("BooksManagement")]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BooksManagementController(ILibraryManager library, IUserManager users, ILibraryOperationsClient operations,
    IBookTrashFence? trashFence = null) : ControllerBase
{
    [HttpGet("Capabilities")]
    public Task<IActionResult> GetCapabilities(CancellationToken cancellationToken) => WithSessionAsync(async user =>
        WireResponse(await operations.GetCapabilitiesAsync(user.Id, cancellationToken).ConfigureAwait(false)));

    [HttpPost("Books/{bookId}/TrashPreview")]
    [RequestSizeLimit(LibraryOperationsWire.MaxRequestBytes)]
    public Task<IActionResult> PreviewTrash([FromRoute] string bookId, CancellationToken cancellationToken) => WithSessionAsync(async user =>
    {
        if (!LibraryOperationsWire.TryBookId(bookId, out Guid itemId)
            || await ReadBodyAsync(cancellationToken).ConfigureAwait(false) is not { Count: 0 })
        {
            return InvalidRequest();
        }

        return IsVisibleBook(user, itemId)
            ? WireResponse(await operations.PreviewTrashAsync(user.Id, itemId, cancellationToken).ConfigureAwait(false))
            : Error(404, "unavailable");
    });

    [HttpPost("Books/{bookId}/Trash")]
    [RequestSizeLimit(LibraryOperationsWire.MaxRequestBytes)]
    public Task<IActionResult> Trash([FromRoute] string bookId, CancellationToken cancellationToken) => WithSessionAsync(async user =>
    {
        if (!LibraryOperationsWire.TryBookId(bookId, out Guid itemId)
            || await ReadBodyAsync(cancellationToken).ConfigureAwait(false) is not { Count: 2 } body
            || !body.TryGetValue("confirmationToken", out string? token)
            || !LibraryOperationsWire.IsOpaqueValue(token, LibraryOperationsWire.MaxRequestBytes)
            || !body.TryGetValue("idempotencyKey", out string? key)
            || !LibraryOperationsWire.TryUuidV4(key, out Guid requestKey))
        {
            return InvalidRequest();
        }

        if (!IsVisibleBook(user, itemId))
        {
            // A completed move may already have removed the Jellyfin item. Only check the current
            // caller's durable operation, then let the service validate the full replay payload.
            var previous = await operations.GetOperationAsync(user.Id, requestKey, cancellationToken).ConfigureAwait(false);
            if (previous.BookId != bookId || previous.Operation != "trash")
            {
                return Error(404, "unavailable");
            }
        }

        if (trashFence is null || operations is not RemoteLibraryOperationsClient remote || remote.Backend is not { } backend)
        {
            return Submission(await operations.TrashAsync(user.Id, itemId, token, requestKey, cancellationToken).ConfigureAwait(false));
        }

        var grants = await operations.GetCapabilitiesAsync(user.Id, cancellationToken).ConfigureAwait(false);
        if (!grants.Capabilities.Contains("books.manage", StringComparer.Ordinal))
        {
            return Error(403, "forbidden");
        }

        var intent = new BookTrashRequest(user.Id, itemId, requestKey, backend);
        if (trashFence.FindInactive(itemId) is { } interrupted && interrupted != intent)
        {
            await remote.RecoverTrashAsync(trashFence, interrupted).ConfigureAwait(false);
        }

        using var lease = trashFence.TryAcquire(intent);
        if (lease is null)
        {
            // An accepted operation remains retrievable during later delivery.
            try
            {
                var previous = await operations.GetOperationAsync(user.Id, requestKey, cancellationToken).ConfigureAwait(false);
                if (previous.BookId != bookId || previous.Operation != "trash")
                {
                    return Error(409, "busy");
                }
            }
            catch (LibraryOperationException exception) when (exception.StatusCode == 404)
            {
                return Error(409, "busy");
            }

            return Submission(await operations.TrashAsync(user.Id, itemId, token, requestKey, cancellationToken).ConfigureAwait(false));
        }

        LibrarySubmission submission;
        try
        {
            // The durable fence must survive a disconnected browser or a server restart.
            submission = await operations.TrashAsync(user.Id, itemId, token, requestKey, CancellationToken.None).ConfigureAwait(false);
        }
        catch (LibraryOperationException error)
        {
            LibraryReceipt? recovered;
            try
            {
                recovered = await remote.SettleTrashAsync(user.Id, itemId, requestKey).ConfigureAwait(false);
            }
            catch (LibraryOperationException)
            {
                return Error(503, "unavailable");
            }

            if (recovered is null)
            {
                trashFence.Complete(intent);
                throw;
            }

            if (error.Error == "key_conflict")
            {
                if (RemoteLibraryOperationsClient.MoveSettled(recovered))
                {
                    trashFence.Complete(intent);
                }
                throw;
            }

            submission = new LibrarySubmission(recovered, true);
        }

        if (RemoteLibraryOperationsClient.MoveSettled(submission.Receipt))
        {
            trashFence.Complete(intent);
        }

        return Submission(submission);
    });

    [HttpGet("Trash")]
    public Task<IActionResult> ListTrash(CancellationToken cancellationToken) => WithSessionAsync(async user =>
    {
        string? cursor = null;
        if (Request.Query.Count != 0
            && (!Request.Query.TryGetValue("cursor", out var values) || values.Count != 1
                || !LibraryOperationsWire.IsOpaqueValue(cursor = values[0], LibraryOperationsWire.MaxCursorLength)))
        {
            return InvalidRequest();
        }

        return WireResponse(await operations.ListTrashAsync(user.Id, cursor, cancellationToken).ConfigureAwait(false));
    }, allowedQuery: "cursor");

    [HttpGet("Trash/{receiptId}")]
    public Task<IActionResult> GetReceipt([FromRoute] string receiptId, CancellationToken cancellationToken) => WithSessionAsync(async user =>
        LibraryOperationsWire.TryUuidV4(receiptId, out Guid id)
            ? WireResponse(await operations.GetReceiptAsync(user.Id, id, cancellationToken).ConfigureAwait(false))
            : InvalidRequest());

    [HttpGet("Operations")]
    public Task<IActionResult> GetOperation(CancellationToken cancellationToken) => WithSessionAsync(async user =>
    {
        if (!Request.Query.TryGetValue("key", out var values) || values.Count != 1
            || !LibraryOperationsWire.TryUuidV4(values[0], out Guid key))
        {
            return InvalidRequest();
        }

        var receipt = await operations.GetOperationAsync(user.Id, key, cancellationToken).ConfigureAwait(false);
        if (RemoteLibraryOperationsClient.MoveSettled(receipt) && operations is RemoteLibraryOperationsClient { Backend: { } backend }
            && LibraryOperationsWire.TryBookId(receipt.BookId, out Guid book))
        {
            trashFence?.Complete(new BookTrashRequest(user.Id, book, key, backend));
        }

        return WireResponse(receipt);
    }, allowedQuery: "key");

    [HttpPost("Trash/{receiptId}/Restore")]
    [RequestSizeLimit(LibraryOperationsWire.MaxRequestBytes)]
    public Task<IActionResult> Restore([FromRoute] string receiptId, CancellationToken cancellationToken) => WithSessionAsync(async user =>
    {
        if (!LibraryOperationsWire.TryUuidV4(receiptId, out Guid id)
            || await ReadBodyAsync(cancellationToken).ConfigureAwait(false) is not { Count: 1 } body
            || !body.TryGetValue("idempotencyKey", out string? key)
            || !LibraryOperationsWire.TryUuidV4(key, out Guid requestKey))
        {
            return InvalidRequest();
        }

        return Submission(await operations.RestoreAsync(user.Id, id, requestKey, cancellationToken).ConfigureAwait(false));
    });

    private async Task<IActionResult> WithSessionAsync(Func<User, Task<JsonResult>> action, string? allowedQuery = null)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (User.Identity?.IsAuthenticated != true
            || !bool.TryParse(User.FindFirst("Jellyfin-IsApiKey")?.Value, out bool isApiKey) || isApiKey
            || !LibraryOperationsWire.TryBookId(User.FindFirst("Jellyfin-UserId")?.Value, out Guid userId)
            || users.GetUserById(userId) is not { } user || user.HasPermission(PermissionKind.IsDisabled))
        {
            return Error(401, "unauthorized");
        }

        if (Request.Query.Keys.Any(key => key != allowedQuery))
        {
            return InvalidRequest();
        }

        try
        {
            return await action(user).ConfigureAwait(false);
        }
        catch (LibraryOperationException exception)
        {
            return Error(exception.StatusCode, exception.Error);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return Error(503, "unavailable");
        }
    }

    private bool IsVisibleBook(User user, Guid itemId) =>
        library.GetItemById<Book>(itemId, user) is { IsVirtualItem: false, Path: { Length: > 0 } path }
        && Path.IsPathFullyQualified(path);

    private async Task<Dictionary<string, string>?> ReadBodyAsync(CancellationToken cancellationToken)
    {
        if (Request.ContentLength > LibraryOperationsWire.MaxRequestBytes || !Request.HasJsonContentType())
        {
            return null;
        }

        byte[] buffer = new byte[LibraryOperationsWire.MaxRequestBytes + 1];
        int length = 0;
        try
        {
            while (length < buffer.Length)
            {
                int read = await Request.Body.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                length += read;
            }

            if (length == buffer.Length)
            {
                return null;
            }

            using JsonDocument json = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 2 });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            Dictionary<string, string> values = new(StringComparer.Ordinal);
            foreach (JsonProperty property in json.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String || !values.TryAdd(property.Name, property.Value.GetString()!))
                {
                    return null;
                }
            }

            return values;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static JsonResult Submission(LibrarySubmission submission) =>
        WireResponse(submission.Receipt, submission.IsReplay ? 200 : 202);

    private static JsonResult InvalidRequest() => Error(400, "invalid_request");

    private static JsonResult Error(int statusCode, string error) => WireResponse(new { error }, statusCode);

    private static JsonResult WireResponse<T>(T value, int statusCode = 200) => new(value, LibraryOperationsWire.Json)
    {
        StatusCode = statusCode,
    };
}
