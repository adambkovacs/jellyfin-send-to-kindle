using System.Text.Json;
using Jellyfin.Plugin.SendToKindle.Artwork;
using Jellyfin.Plugin.SendToKindle.BooksUpload;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SendToKindle.Controllers;

[ApiController]
[Authorize]
[Route("BooksUpload")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BooksUploadController(
    ArtworkSessions sessions, BooksUploadIngress ingress, RemoteBooksUploadClient upload) : ControllerBase
{
    private const int MaxFileBytes = 100 * 1024 * 1024;
    private const int MaxCommitBytes = 8192;
    private const int MaxStageBytes = MaxFileBytes + 64 * 1024;
    private static readonly string? UploadOrigin = Environment.GetEnvironmentVariable("BOOKS_UPLOAD_ORIGIN");

    [HttpPost]
    [RequestSizeLimit(MaxStageBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxStageBytes, ValueCountLimit = 5, ValueLengthLimit = 1024)]
    public Task<IActionResult> Stage(CancellationToken cancellationToken) => WithActor(async actor =>
    {
        if (!Request.HasFormContentType || Request.ContentType?.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase) != true)
            return Invalid();

        IFormCollection form;
        try
        {
            form = await Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return Invalid();
        }

        if (form.Files.Count != 1 || form.Files[0].Name != "book"
            || !form.TryGetValue("idempotencyKey", out var keys) || keys.Count != 1 || !TryId(keys[0], out var key))
            return Invalid();

        var manual = new Dictionary<string, string>();
        foreach (var (name, values) in form)
        {
            if (name == "idempotencyKey") continue;
            if (name is not ("title" or "author" or "kind") || values.Count != 1 || values[0] is not { } value)
                return Invalid();
            manual.Add(name, value);
        }

        var file = form.Files[0];
        if (file.Length > MaxFileBytes) return Error(413, "too_large");
        await using var stream = file.OpenReadStream();
        return Wire(await upload.StageAsync(actor, key, stream, file.Length, file.FileName, manual, cancellationToken).ConfigureAwait(false));
    }, mutation: true);

    [HttpGet("Capabilities")]
    public Task<IActionResult> Capabilities(CancellationToken cancellationToken) => WithActor(async actor =>
        Wire(await upload.CapabilitiesAsync(actor, cancellationToken).ConfigureAwait(false)));

    [HttpGet("{uploadId}")]
    public Task<IActionResult> Receipt(string uploadId, CancellationToken cancellationToken) => WithActor(async actor =>
        TryId(uploadId, out var id)
            ? Wire(await upload.GetAsync(actor, id, cancellationToken).ConfigureAwait(false))
            : Invalid());

    [HttpGet("{uploadId}/cover")]
    public Task<IActionResult> Cover(string uploadId, CancellationToken cancellationToken) => WithActor(async actor =>
        TryId(uploadId, out var id)
            ? Wire(await upload.CoverAsync(actor, id, cancellationToken).ConfigureAwait(false))
            : Invalid());

    [HttpPost("{uploadId}/commit")]
    [RequestSizeLimit(MaxCommitBytes)]
    public Task<IActionResult> Commit(string uploadId, CancellationToken cancellationToken) => WithActor(async actor =>
    {
        if (!TryId(uploadId, out var id) || !Request.HasJsonContentType()
            || Request.ContentLength is not (> 0 and <= MaxCommitBytes))
            return Invalid();

        try
        {
            using var body = await JsonDocument.ParseAsync(Request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (body.RootElement.ValueKind != JsonValueKind.Object) return Invalid();

            var fields = new Dictionary<string, JsonElement>();
            foreach (var field in body.RootElement.EnumerateObject())
                if (field.Name is not ("idempotencyKey" or "manual" or "keepBoth") || !fields.TryAdd(field.Name, field.Value))
                    return Invalid();

            if (!fields.TryGetValue("idempotencyKey", out var key) || key.ValueKind != JsonValueKind.String
                || !TryId(key.GetString(), out var requestKey) || !fields.TryGetValue("manual", out var metadata)
                || metadata.ValueKind != JsonValueKind.Object)
                return Invalid();

            var manual = new Dictionary<string, string>();
            foreach (var field in metadata.EnumerateObject())
                if (field.Value.ValueKind != JsonValueKind.String || !manual.TryAdd(field.Name, field.Value.GetString()!))
                    return Invalid();

            var keepBoth = fields.GetValueOrDefault("keepBoth").ValueKind;
            if (keepBoth is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
                return Invalid();

            return Wire(await upload.CommitAsync(actor, id, requestKey, manual, keepBoth == JsonValueKind.True, cancellationToken).ConfigureAwait(false));
        }
        catch (JsonException)
        {
            return Invalid();
        }
    }, mutation: true);

    private async Task<IActionResult> WithActor(Func<Guid, Task<IActionResult>> action, bool mutation = false)
    {
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (Request.Query.Count != 0) return Invalid();
        if (sessions.HeaderSession(HttpContext) is not { } device || sessions.GetActiveUser(device.UserId) is null)
            return Error(401, "unauthorized");
        if (!ingress.Allows(HttpContext.Connection.RemoteIpAddress)
            || (mutation && !ArtworkSessionController.SameOrigin(Request, UploadOrigin)))
            return Error(403, "forbidden");

        return await action(device.UserId).ConfigureAwait(false);
    }

    private static bool TryId(string? value, out Guid id)
    {
        if (!Guid.TryParseExact(value, "D", out id) || value != id.ToString("D")) return false;
        return value[14] == '4' && value[19] is '8' or '9' or 'a' or 'b';
    }

    private IActionResult Wire(UploadReply reply)
    {
        Response.StatusCode = (int)reply.Status;
        return File(reply.Body, reply.ContentType);
    }

    private JsonResult Invalid() => Error(400, "invalid_request");
    private JsonResult Error(int status, string code) => new(new { error = code }) { StatusCode = status };
}
