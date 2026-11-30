using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Jellyfin.Plugin.SendToKindle.Delivery;

namespace Jellyfin.Plugin.SendToKindle.LibraryManagement;

public sealed class RemoteLibraryOperationsClient : ILibraryOperationsClient, IDisposable
{
    private readonly Uri? _baseAddress;
    private readonly AuthenticationHeaderValue? _authorization;
    private readonly HttpClient _httpClient;

    internal string? Backend => _baseAddress?.AbsoluteUri;

    public RemoteLibraryOperationsClient()
        : this(
            Environment.GetEnvironmentVariable("BOOKS_MANAGEMENT_URL"),
            Environment.GetEnvironmentVariable("BOOKS_MANAGEMENT_TOKEN"),
            RemoteDeliveryClient.CreateTransport(),
            Environment.GetEnvironmentVariable("KINDLE_DELIVERY_TOKEN"))
    {
    }

    internal RemoteLibraryOperationsClient(string? baseAddress, string? token, HttpMessageHandler transport, string? deliveryToken = null)
    {
        _httpClient = new HttpClient(transport)
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 1024 * 1024,
        };

        if (Uri.TryCreate(baseAddress, UriKind.Absolute, out Uri? uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
        {
            _baseAddress = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        }

        if (!string.IsNullOrEmpty(token) && token != deliveryToken
            && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/' or '='))
        {
            _authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    public async Task<LibraryCapabilities> GetCapabilitiesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var (response, _) = await SendAsync<LibraryCapabilities>(
            HttpMethod.Get, "v1/library/capabilities", userId, null, cancellationToken).ConfigureAwait(false);
        if (response.Capabilities is null || response.Capabilities.Length > 32)
        {
            throw Unavailable();
        }

        return new LibraryCapabilities(response.Capabilities
            .Where(value => value is "books.manage" or "books.upload")
            .Distinct(StringComparer.Ordinal).ToArray());
    }

    internal async Task CheckUploadStorageAsync(Guid userId, Guid libraryId, CancellationToken cancellationToken)
    {
        var (report, _) = await SendAsync<UploadStorageReport>(HttpMethod.Get,
            $"v1/library/upload-storage?libraryId={libraryId:N}", userId, null, cancellationToken).ConfigureAwait(false);
        if (report.LibraryId != libraryId.ToString("N") || !report.CatalogMappingMatches || !report.GatewayReadable || !report.WriterReady)
            throw Unavailable();
    }

    private sealed record UploadStorageReport(string LibraryId, bool CatalogMappingMatches, bool GatewayReadable, bool WriterReady);

    public async Task<TrashPreview> PreviewTrashAsync(Guid userId, Guid bookId, CancellationToken cancellationToken)
    {
        var (preview, _) = await SendAsync<TrashPreview>(
            HttpMethod.Post, $"v1/books/{bookId:N}/trash-preview", userId, JsonContent.Create(new { }), cancellationToken)
            .ConfigureAwait(false);
        return preview.BookId == bookId.ToString("N") && ValidTitle(preview.Title) && ValidAuthor(preview.Author)
            && LibraryOperationsWire.IsOpaqueValue(preview.ConfirmationToken, LibraryOperationsWire.MaxRequestBytes)
            && ValidTimestamp(preview.ExpiresAt)
            ? preview
            : throw Unavailable();
    }

    public async Task<LibrarySubmission> TrashAsync(
        Guid userId, Guid bookId, string confirmationToken, Guid key, CancellationToken cancellationToken)
    {
        var (receipt, status) = await SendAsync<LibraryReceipt>(
            HttpMethod.Post, $"v1/books/{bookId:N}/trash", userId,
            JsonContent.Create(new { confirmationToken, idempotencyKey = key.ToString("D") }), cancellationToken,
            acceptsSubmission: true).ConfigureAwait(false);
        if (receipt.BookId != bookId.ToString("N") || receipt.Operation != "trash")
        {
            throw Unavailable();
        }

        return new LibrarySubmission(ValidateReceipt(receipt), status == HttpStatusCode.OK);
    }

    public async Task<TrashPage> ListTrashAsync(Guid userId, string? cursor, CancellationToken cancellationToken)
    {
        string path = cursor is null ? "v1/trash" : "v1/trash?cursor=" + Uri.EscapeDataString(cursor);
        var (page, _) = await SendAsync<TrashPage>(HttpMethod.Get, path, userId, null, cancellationToken).ConfigureAwait(false);
        if (page.Items is null || page.Items.Length > 100
            || (page.NextCursor is not null && !LibraryOperationsWire.IsOpaqueValue(page.NextCursor, LibraryOperationsWire.MaxCursorLength)))
        {
            throw Unavailable();
        }

        foreach (var receipt in page.Items)
        {
            ValidateReceipt(receipt);
        }

        return page;
    }

    public async Task<LibraryReceipt> GetReceiptAsync(Guid userId, Guid receiptId, CancellationToken cancellationToken)
    {
        var (receipt, _) = await SendAsync<LibraryReceipt>(
            HttpMethod.Get, $"v1/trash/{receiptId:D}", userId, null, cancellationToken).ConfigureAwait(false);
        return receipt.ReceiptId == receiptId.ToString("D") ? ValidateReceipt(receipt) : throw Unavailable();
    }

    public async Task<LibraryReceipt> GetOperationAsync(Guid userId, Guid key, CancellationToken cancellationToken)
    {
        var (receipt, _) = await SendAsync<LibraryReceipt>(
            HttpMethod.Get, $"v1/library/operations?key={key:D}", userId, null, cancellationToken).ConfigureAwait(false);
        return ValidateReceipt(receipt);
    }

    internal async Task<LibraryReceipt?> SettleTrashAsync(Guid userId, Guid bookId, Guid key)
    {
        var (result, _) = await SendAsync<TrashSettlement>(HttpMethod.Post, "v1/library/operations/settle-trash", userId,
            JsonContent.Create(new { bookId = bookId.ToString("N"), idempotencyKey = key.ToString("D") }),
            CancellationToken.None).ConfigureAwait(false);
        if (result.Cancelled == true && result.Receipt is null)
        {
            return null;
        }

        if (result.Cancelled == false && result.Receipt is { Operation: "trash" } receipt
            && receipt.BookId == bookId.ToString("N"))
        {
            return ValidateReceipt(receipt);
        }

        throw Unavailable();
    }

    internal async Task RecoverTrashAsync(IBookTrashFence fence, BookTrashRequest request)
    {
        if (request.Backend != Backend)
        {
            return;
        }

        using var lease = fence.TryAcquire(request);
        if (lease is null)
        {
            return;
        }

        try
        {
            var receipt = await SettleTrashAsync(request.Actor, request.Book, request.Key).ConfigureAwait(false);
            if (receipt is null || MoveSettled(receipt))
            {
                fence.Complete(request);
            }
        }
        catch (LibraryOperationException)
        {
            // Preserve unresolved intent. A failed lookup cannot release the fence.
        }
    }

    internal static bool MoveSettled(LibraryReceipt receipt) =>
        receipt.Operation == "trash" && receipt.Status is "trashed" or "restored" or "failed";

    private sealed record TrashSettlement(bool? Cancelled, LibraryReceipt? Receipt);

    public async Task<LibrarySubmission> RestoreAsync(Guid userId, Guid receiptId, Guid key, CancellationToken cancellationToken)
    {
        var (receipt, status) = await SendAsync<LibraryReceipt>(
            HttpMethod.Post, $"v1/trash/{receiptId:D}/restore", userId,
            JsonContent.Create(new { idempotencyKey = key.ToString("D") }), cancellationToken,
            acceptsSubmission: true).ConfigureAwait(false);
        return receipt.Operation == "restore"
            ? new LibrarySubmission(ValidateReceipt(receipt), status == HttpStatusCode.OK)
            : throw Unavailable();
    }

    public void Dispose() => _httpClient.Dispose();

    private async Task<(T Body, HttpStatusCode Status)> SendAsync<T>(
        HttpMethod method, string path, Guid userId, HttpContent? content, CancellationToken cancellationToken,
        bool acceptsSubmission = false) where T : class
    {
        using HttpRequestMessage request = new(method, path) { Content = content };
        if (_baseAddress is null || _authorization is null || userId == Guid.Empty)
        {
            throw Unavailable();
        }

        request.RequestUri = new Uri(_baseAddress, path);
        request.Headers.Authorization = _authorization;
        request.Headers.Add("X-Jellyfin-User", userId.ToString("N"));

        try
        {
            using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK
                || (acceptsSubmission && response.StatusCode == HttpStatusCode.Accepted))
            {
                T body = await response.Content.ReadFromJsonAsync<T>(LibraryOperationsWire.Json, cancellationToken)
                    .ConfigureAwait(false) ?? throw Unavailable();
                return (body, response.StatusCode);
            }

            throw await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException or InvalidOperationException or ArgumentException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Unavailable();
        }
    }

    private static async Task<LibraryOperationException> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        int status = (int)response.StatusCode;
        if (status is not (400 or 401 or 403 or 404 or 409 or 410 or 422 or 503))
        {
            return Unavailable();
        }

        var body = await response.Content.ReadFromJsonAsync<ErrorResponse>(LibraryOperationsWire.Json, cancellationToken)
            .ConfigureAwait(false);
        return (status, body?.Error) switch
        {
            (400, "invalid_request") or (401, "unauthorized" or "sign_in_required") or (403, "forbidden")
                or (404 or 503, "unavailable")
                or (409, "stale_confirmation" or "confirmation_used" or "key_conflict" or "busy" or "restore_conflict" or "reconciliation_required" or "storage_mapping_mismatch")
                or (410, "expired") or (422, "unsupported_layout") => new LibraryOperationException(status, body.Error),
            _ => Unavailable(),
        };
    }

    private static LibraryReceipt ValidateReceipt(LibraryReceipt? receipt)
    {
        return receipt is not null && LibraryOperationsWire.TryUuidV4(receipt.ReceiptId, out _)
            && LibraryOperationsWire.TryBookId(receipt.BookId, out _)
            && ValidTitle(receipt.Title) && ValidAuthor(receipt.Author) && ValidTimestamp(receipt.UpdatedAt)
            && receipt.Operation is "trash" or "restore"
            && receipt.Status is "moving" or "trashed" or "restoring" or "restored" or "failed" or "unknown"
            && receipt.Indexing is "pending" or "complete" or "failed"
            ? receipt
            : throw Unavailable();
    }

    private static bool ValidTitle(string? value) => value is { Length: > 0 and <= 1024 } && !value.All(char.IsWhiteSpace);

    private static bool ValidAuthor(string? value) => value is null || value.Length <= 1024;

    private static bool ValidTimestamp(string? value) =>
        value is { Length: > 0 and <= 40 }
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static LibraryOperationException Unavailable() => new(503, "unavailable");

    private sealed record ErrorResponse(string Error);
}
