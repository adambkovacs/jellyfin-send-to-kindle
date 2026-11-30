using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Jellyfin.Plugin.SendToKindle.Delivery;
using Jellyfin.Plugin.SendToKindle.Settings;

namespace Jellyfin.Plugin.SendToKindle.BooksUpload;

internal sealed record UploadReply(HttpStatusCode Status, string ContentType, byte[] Body);

public sealed class RemoteBooksUploadClient : IDisposable
{
    private const int MaxFileBytes = 100 * 1024 * 1024;
    private const int MaxCoverBytes = 4 * 1024 * 1024;
    private const int MaxJsonBytes = 256 * 1024;
    private readonly HttpClient _client;
    private readonly Func<BooksUploadSettings> _settings;

    internal RemoteBooksUploadClient(string? endpoint, string? token)
        : this(endpoint, token, RemoteDeliveryClient.CreateTransport())
    {
    }

    internal RemoteBooksUploadClient(string? endpoint, string? token, HttpMessageHandler transport)
        : this(() => new BooksUploadSettings { BackendUrl = endpoint, BridgeToken = token }, transport)
    {
    }

    internal RemoteBooksUploadClient(Func<BooksUploadSettings> settings, HttpMessageHandler transport)
    {
        _settings = settings;
        _client = new HttpClient(transport)
        {
            MaxResponseContentBufferSize = MaxCoverBytes,
            Timeout = TimeSpan.FromMinutes(6),
        };
    }

    internal Task<UploadReply> StageAsync(
        Guid actor, Guid key, Stream book, long length, string filename,
        IReadOnlyDictionary<string, string> manual, CancellationToken cancellationToken)
    {
        if (length is <= 0 or > MaxFileBytes || !book.CanSeek || book.Length - book.Position != length
            || string.IsNullOrWhiteSpace(filename)
            || filename.Length > 255 || filename.Any(c => char.IsControl(c) || c is '/' or '\\' or '"'))
        {
            return Task.FromResult(Error(HttpStatusCode.BadRequest, "invalid_request"));
        }

        if (!ValidManual(manual))
        {
            return Task.FromResult(Error(HttpStatusCode.BadRequest, "invalid_request"));
        }

        var multipart = new MultipartFormDataContent();
        var file = new StreamContent(book);
        file.Headers.ContentLength = length;
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(file, "book", filename);
        multipart.Add(new StringContent(key.ToString("D")), "idempotencyKey");
        foreach (var pair in manual)
        {
            multipart.Add(new StringContent(pair.Value), pair.Key);
        }

        return SendAsync(HttpMethod.Post, "v1/uploads", actor, multipart, false, cancellationToken);
    }

    internal Task<UploadReply> CapabilitiesAsync(Guid actor, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, "v1/uploads/capabilities", actor, null, false, cancellationToken);

    internal Task<UploadReply> GetAsync(Guid actor, Guid uploadId, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, $"v1/uploads/{uploadId:D}", actor, null, false, cancellationToken);

    internal Task<UploadReply> CoverAsync(Guid actor, Guid uploadId, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, $"v1/uploads/{uploadId:D}/cover", actor, null, true, cancellationToken);

    internal Task<UploadReply> CommitAsync(
        Guid actor, Guid uploadId, Guid key, IReadOnlyDictionary<string, string> manual,
        bool keepBoth, CancellationToken cancellationToken) =>
        ValidManual(manual)
            ? SendAsync(HttpMethod.Post, $"v1/uploads/{uploadId:D}/commit", actor,
                CommitContent(key, manual, keepBoth),
                false, cancellationToken)
            : Task.FromResult(Error(HttpStatusCode.BadRequest, "invalid_request"));

    private static HttpContent CommitContent(Guid key, IReadOnlyDictionary<string, string> manual, bool keepBoth)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(
            new { idempotencyKey = key.ToString("D"), manual, keepBoth }));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    public void Dispose() => _client.Dispose();

    private static bool ValidManual(IReadOnlyDictionary<string, string> manual) =>
        manual.Count <= 3 && manual.All(pair => (pair.Key is "title" or "author" or "kind") && pair.Value.Length <= 180);

    private async Task<UploadReply> SendAsync(
        HttpMethod method, string path, Guid actor, HttpContent? content, bool cover, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        try
        {
            var settings = _settings();
            var endpoint = BooksUploadSettings.NormalizeBackend(settings.BackendUrl);
            if (endpoint is null || !BooksUploadSettings.ValidToken(settings.BridgeToken) || actor == Guid.Empty)
                return Error(HttpStatusCode.ServiceUnavailable, "unavailable");

            request.RequestUri = new Uri(endpoint, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.BridgeToken);
            request.Headers.Add("X-Jellyfin-User", actor.ToString("N"));
            using HttpResponseMessage response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is not (200 or 400 or 401 or 403 or 404 or 409 or 410 or 413 or 422 or 503))
            {
                return Error(HttpStatusCode.ServiceUnavailable, "unavailable");
            }

            string expectedType = status == 200 && cover ? "image/jpeg" : "application/json";
            int maxLength = status == 200 && cover ? MaxCoverBytes : MaxJsonBytes;
            byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (body.Length == 0 || body.Length > maxLength
                || response.Content.Headers.ContentType?.MediaType != expectedType
                || (expectedType == "image/jpeg" && (body.Length < 2 || body[0] != 0xff || body[1] != 0xd8)))
            {
                return Error(HttpStatusCode.ServiceUnavailable, "unavailable");
            }

            return new UploadReply(response.StatusCode, expectedType, body);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or JsonException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Error(HttpStatusCode.ServiceUnavailable, "unavailable");
        }
    }

    private static UploadReply Error(HttpStatusCode status, string code) =>
        new(status, "application/json", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { error = code }));
}
