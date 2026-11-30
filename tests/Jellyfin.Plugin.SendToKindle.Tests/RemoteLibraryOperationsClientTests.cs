using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.SendToKindle.Delivery;
using Jellyfin.Plugin.SendToKindle.LibraryManagement;

namespace Jellyfin.Plugin.SendToKindle.Tests;

public sealed class RemoteLibraryOperationsClientTests
{
    private const string BaseAddress = "https://library.example.invalid/private/";
    private const string Bearer = "management-test-token";
    private static readonly Guid UserId = Guid.NewGuid();
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ARecoveredMoveReleasesTheFenceAfterBackendCancellation()
    {
        string state = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var send = new DeliveryRequest(UserId, Guid.NewGuid(), "fixture", "original", Guid.NewGuid());
        var move = new BookTrashRequest(UserId, send.BookId, Guid.NewGuid(), BaseAddress);
        using var endpoint = new RemoteLibraryOperationsClient(BaseAddress, Bearer,
            new RecordingHandler(async (request, cancellationToken) =>
            {
                Assert.Equal("/private/v1/library/operations/settle-trash", request.RequestUri?.AbsolutePath);
                Assert.Equal(UserId.ToString("N"), Assert.Single(request.Headers.GetValues("X-Jellyfin-User")));
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
                Assert.Equal(move.Key, body.GetProperty("idempotencyKey").GetGuid());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { cancelled = true, receipt = (object?)null }),
                };
            }));
        try
        {
            using (var journal = new DeliveryJournal(state))
            {
                using var dispatched = journal.TryAcquire(move);
                Assert.NotNull(dispatched);
            }

            using var reopened = new DeliveryJournal(state);
            Assert.Equal(move, reopened.FindInactive(send.BookId));
            await endpoint.RecoverTrashAsync(reopened, move);
            Assert.Null(reopened.FindInactive(send.BookId));
            Assert.False(reopened.Reserve(send, Settings.DeliveryMode.Smtp).Replay);
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    [Fact]
    public async Task PublishedFixturesMatchMethodsPathsAndProjections()
    {
        var fixture = ReadFixtures();
        var preview = fixture.GetProperty("preview");
        var trashRequest = fixture.GetProperty("trashRequest");
        var trashReceipt = fixture.GetProperty("trashReceipt");
        var restoreRequest = fixture.GetProperty("restoreRequest");
        Guid bookId = Guid.Parse(preview.GetProperty("bookId").GetString()!);
        Guid receiptId = trashReceipt.GetProperty("receiptId").GetGuid();
        Guid trashKey = trashRequest.GetProperty("idempotencyKey").GetGuid();
        Guid restoreKey = restoreRequest.GetProperty("idempotencyKey").GetGuid();
        string confirmationToken = trashRequest.GetProperty("confirmationToken").GetString()!;
        var empty = JsonSerializer.SerializeToElement(new { });
        var projectedPage = JsonSerializer.SerializeToElement(new { items = new[] { trashReceipt }, nextCursor = "next-token" });
        var restoreReceipt = AddFields(trashReceipt, ("operation", "restore"), ("status", "restored"));

        var requests = new Queue<(HttpMethod Method, string Path, HttpStatusCode Status, JsonElement? Body, JsonElement Response)>(
        [
            (HttpMethod.Get, "v1/library/capabilities", HttpStatusCode.OK, null,
                JsonSerializer.SerializeToElement(new { capabilities = new[] { "books.manage", "books.upload", "ignored-scope" }, secret = "ignored" })),
            (HttpMethod.Post, $"v1/books/{bookId:N}/trash-preview", HttpStatusCode.OK, empty, AddFields(preview, ("sourcePath", "/private/path"))),
            (HttpMethod.Post, $"v1/books/{bookId:N}/trash", HttpStatusCode.Accepted, trashRequest, AddFields(trashReceipt, ("digest", "ignored"))),
            (HttpMethod.Post, $"v1/books/{bookId:N}/trash", HttpStatusCode.OK, trashRequest, trashReceipt),
            (HttpMethod.Get, $"v1/library/operations?key={trashKey:D}", HttpStatusCode.OK, null, trashReceipt),
            (HttpMethod.Get, "v1/trash?cursor=a%2Bb%26c%3D%2F", HttpStatusCode.OK, null, projectedPage),
            (HttpMethod.Get, $"v1/trash/{receiptId:D}", HttpStatusCode.OK, null, trashReceipt),
            (HttpMethod.Post, $"v1/trash/{receiptId:D}/restore", HttpStatusCode.Accepted, restoreRequest, restoreReceipt),
        ]);
        var handler = new RecordingHandler(async (request, cancellationToken) =>
        {
            var expected = requests.Dequeue();
            Assert.Equal(expected.Method, request.Method);
            Assert.Equal(BaseAddress + expected.Path, request.RequestUri?.AbsoluteUri);
            Assert.Equal(UserId.ToString("N"), Assert.Single(request.Headers.GetValues("X-Jellyfin-User")));
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Bearer, request.Headers.Authorization?.Parameter);
            Assert.False(request.Headers.Contains("Cookie"));
            if (expected.Body is { } body)
            {
                Assert.NotNull(request.Content);
                Assert.Equal("application/json", request.Content.Headers.ContentType?.MediaType);
                using var actual = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
                Assert.True(JsonElement.DeepEquals(body, actual.RootElement));
            }
            else
            {
                Assert.Null(request.Content);
            }

            return new HttpResponseMessage(expected.Status) { Content = JsonContent.Create(expected.Response) };
        });
        using var client = new RemoteLibraryOperationsClient(BaseAddress, Bearer, handler);

        AssertProjection(fixture.GetProperty("capabilities"), await client.GetCapabilitiesAsync(UserId, CancellationToken));
        AssertProjection(preview, await client.PreviewTrashAsync(UserId, bookId, CancellationToken));
        var submitted = await client.TrashAsync(UserId, bookId, confirmationToken, trashKey, CancellationToken);
        Assert.False(submitted.IsReplay);
        AssertProjection(trashReceipt, submitted.Receipt);
        var replayed = await client.TrashAsync(UserId, bookId, confirmationToken, trashKey, CancellationToken);
        Assert.True(replayed.IsReplay);
        AssertProjection(trashReceipt, replayed.Receipt);
        AssertProjection(trashReceipt, await client.GetOperationAsync(UserId, trashKey, CancellationToken));
        AssertProjection(projectedPage, await client.ListTrashAsync(UserId, "a+b&c=/", CancellationToken));
        AssertProjection(trashReceipt, await client.GetReceiptAsync(UserId, receiptId, CancellationToken));
        var restored = await client.RestoreAsync(UserId, receiptId, restoreKey, CancellationToken);
        Assert.False(restored.IsReplay);
        AssertProjection(restoreReceipt, restored.Receipt);
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData(400, "invalid_request", 400, "invalid_request")]
    [InlineData(401, "unauthorized", 401, "unauthorized")]
    [InlineData(401, "sign_in_required", 401, "sign_in_required")]
    [InlineData(403, "forbidden", 403, "forbidden")]
    [InlineData(404, "unavailable", 404, "unavailable")]
    [InlineData(409, "stale_confirmation", 409, "stale_confirmation")]
    [InlineData(409, "confirmation_used", 409, "confirmation_used")]
    [InlineData(409, "key_conflict", 409, "key_conflict")]
    [InlineData(409, "busy", 409, "busy")]
    [InlineData(409, "restore_conflict", 409, "restore_conflict")]
    [InlineData(409, "reconciliation_required", 409, "reconciliation_required")]
    [InlineData(410, "expired", 410, "expired")]
    [InlineData(422, "unsupported_layout", 422, "unsupported_layout")]
    [InlineData(503, "unavailable", 503, "unavailable")]
    [InlineData(409, "/private/path/secret", 503, "unavailable")]
    [InlineData(403, "key_conflict", 503, "unavailable")]
    [InlineData(302, "forbidden", 503, "unavailable")]
    [InlineData(500, "unavailable", 503, "unavailable")]
    public async Task OnlyAllowlistedErrorsForTheExactStatusReachTheCaller(int status, string error, int browserStatus, string browserError)
    {
        var handler = HandlerReturning((HttpStatusCode)status, JsonContent.Create(new { error, details = "/private/path/secret" }));
        using var client = new RemoteLibraryOperationsClient(BaseAddress, Bearer, handler);
        await AssertError(client.GetOperationAsync(UserId, Guid.NewGuid(), CancellationToken), browserStatus, browserError);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(null, Bearer, null)]
    [InlineData("http://library.example.invalid", Bearer, null)]
    [InlineData("https://private:password@library.example.invalid", Bearer, null)]
    [InlineData("https://library.example.invalid?unsafe=query", Bearer, null)]
    [InlineData("https://library.example.invalid#unsafe-fragment", Bearer, null)]
    [InlineData(BaseAddress, null, "delivery-test-token")]
    [InlineData(BaseAddress, Bearer, Bearer)]
    [InlineData(BaseAddress, "invalid\r\ntoken", null)]
    public async Task IncompleteOrUnsafeConfigurationDoesNotSend(string? endpoint, string? token, string? deliveryToken)
    {
        var handler = new RecordingHandler((_, _) => throw new InvalidOperationException("unexpected request"));
        using var client = new RemoteLibraryOperationsClient(endpoint, token, handler, deliveryToken);
        await AssertError(client.GetCapabilitiesAsync(UserId, CancellationToken));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void ProductionTransportUsesSystemCertificateValidationAndNoRedirectsOrCookies()
    {
        using var handler = RemoteDeliveryClient.CreateTransport();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
    }

    [Fact]
    public async Task OversizedResponsesAndOversizedTrashPagesFailClosed()
    {
        var oversizedBody = HandlerReturning(HttpStatusCode.OK, new StringContent(new string(' ', (1024 * 1024) + 1)));
        using var bodyClient = new RemoteLibraryOperationsClient(BaseAddress, Bearer, oversizedBody);
        await AssertError(bodyClient.GetCapabilitiesAsync(UserId, CancellationToken));

        var tooManyItems = HandlerReturning(HttpStatusCode.OK, JsonContent.Create(new
        {
            items = Enumerable.Repeat(ReadFixtures().GetProperty("trashReceipt"), 101).ToArray(),
            nextCursor = (string?)null,
        }));
        using var pageClient = new RemoteLibraryOperationsClient(BaseAddress, Bearer, tooManyItems);
        await AssertError(pageClient.ListTrashAsync(UserId, null, CancellationToken));
    }

    [Fact]
    public async Task UnexpectedSuccessStatusesAndMismatchedReceiptAreUnavailable()
    {
        var receipt = ReadFixtures().GetProperty("trashReceipt");
        using var pending = new RemoteLibraryOperationsClient(BaseAddress, Bearer,
            HandlerReturning(HttpStatusCode.Accepted, JsonContent.Create(receipt)));
        await AssertError(pending.GetOperationAsync(UserId, Guid.NewGuid(), CancellationToken));
        using var mismatch = new RemoteLibraryOperationsClient(BaseAddress, Bearer,
            HandlerReturning(HttpStatusCode.OK, JsonContent.Create(receipt)));
        await AssertError(mismatch.GetReceiptAsync(UserId, Guid.NewGuid(), CancellationToken));
    }

    [Fact]
    public async Task InterruptedMutationDoesNotAutomaticallyRetry()
    {
        var handler = new RecordingHandler((_, _) => throw new HttpRequestException("private upstream details"));
        using var client = new RemoteLibraryOperationsClient(BaseAddress, Bearer, handler);
        await AssertError(client.TrashAsync(UserId, Guid.NewGuid(), "opaque-token", Guid.NewGuid(), CancellationToken));
        Assert.Equal(1, handler.Calls);
    }

    private static JsonElement ReadFixtures()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "library-operations-v1.json")));
        return json.RootElement.Clone();
    }

    private static JsonElement AddFields(JsonElement value, params (string Name, string Value)[] fields)
    {
        var data = JsonNode.Parse(value.GetRawText())!.AsObject();
        foreach (var field in fields)
        {
            data[field.Name] = field.Value;
        }

        return JsonSerializer.SerializeToElement(data);
    }

    private static void AssertProjection<T>(JsonElement expected, T value) =>
        Assert.True(JsonElement.DeepEquals(expected, JsonSerializer.SerializeToElement(value, LibraryOperationsWire.Json)));

    private static async Task AssertError(Task task, int status = 503, string code = "unavailable")
    {
        var exception = await Assert.ThrowsAsync<LibraryOperationException>(() => task);
        Assert.Equal(status, exception.StatusCode);
        Assert.Equal(code, exception.Error);
        Assert.Equal(code, exception.Message);
    }

    private static RecordingHandler HandlerReturning(HttpStatusCode status, HttpContent content) =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = content }));

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return send(request, cancellationToken);
        }
    }
}
