using System.Net;
using System.Net.Http.Headers;
using Jellyfin.Plugin.SendToKindle.BooksUpload;
using Xunit;

namespace Jellyfin.Plugin.SendToKindle.Tests;

public sealed class RemoteBooksUploadClientTests
{
    private static readonly Guid Actor = Guid.Parse("aabbccdd-1122-4334-8556-77889900aabb");
    private static readonly Guid Stage = Guid.Parse("f6de75fb-af35-4c38-bc1a-43642be2c2cb");
    private const string Endpoint = "https://ingest.example.invalid/internal";
    private const string Token = "synthetic-upload-key";

    [Fact]
    public async Task StagingSendsDedicatedCredentialsAndBookFields()
    {
        var transport = new Stub(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Endpoint + "/v1/uploads", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Token, request.Headers.Authorization?.Parameter);
            Assert.Equal(Actor.ToString("N"), Assert.Single(request.Headers.GetValues("X-Jellyfin-User")));
            Assert.False(request.Headers.Contains("Cookie"));
            var parts = Assert.IsType<MultipartFormDataContent>(request.Content).ToArray();
            Assert.Equal(3, parts.Length);
            Assert.Equal(3L, parts[0].Headers.ContentLength);
            Assert.Equal("book", parts[0].Headers.ContentDisposition!.Name!.Trim('"'));
            Assert.Equal("example.epub", parts[0].Headers.ContentDisposition!.FileName!.Trim('"'));
            Assert.Equal(new byte[] { 1, 2, 3 }, await parts[0].ReadAsByteArrayAsync(cancellationToken));
            Assert.Equal(Stage.ToString("D"), await parts[1].ReadAsStringAsync(cancellationToken));
            Assert.Equal("Sample", await parts[2].ReadAsStringAsync(cancellationToken));
            return Json(HttpStatusCode.OK);
        });
        using var client = new RemoteBooksUploadClient(Endpoint, Token, transport);
        using var book = new MemoryStream(new byte[] { 1, 2, 3 });
        var result = await client.StageAsync(Actor, Stage, book, book.Length, "example.epub",
            new Dictionary<string, string> { ["title"] = "Sample" }, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, result.Status);
    }

    [Theory]
    [InlineData("http://ingest.example.invalid", Token)]
    [InlineData("https://user:password@ingest.example.invalid", Token)]
    [InlineData(Endpoint, "")]
    [InlineData(Endpoint, "a b")]
    public async Task UnsafeConfigurationDoesNotSend(string address, string credential)
    {
        using var client = new RemoteBooksUploadClient(address, credential,
            new Stub((_, _) => throw new InvalidOperationException("Unexpected request")));
        var result = await client.GetAsync(Actor, Stage, CancellationToken.None);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.Status);
    }

    [Fact]
    public async Task InterruptedCommitIsNotRetried()
    {
        int calls = 0;
        using var client = new RemoteBooksUploadClient(Endpoint, Token, new Stub(async (request, cancellationToken) =>
        {
            calls++;
            Assert.Equal(Endpoint + $"/v1/uploads/{Stage:D}/commit", request.RequestUri!.AbsoluteUri);
            Assert.True(request.Content!.Headers.ContentLength is > 0);
            Assert.Equal("application/json", request.Content.Headers.ContentType?.MediaType);
            var body = await request.Content.ReadAsStringAsync(cancellationToken);
            Assert.Contains("\"keepBoth\":true", body, StringComparison.Ordinal);
            Assert.Contains(Stage.ToString("D"), body, StringComparison.Ordinal);
            throw new HttpRequestException("Lost response");
        }));
        var reply = await client.CommitAsync(Actor, Stage, Stage, new Dictionary<string, string>(),
            true, CancellationToken.None);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.Status);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CoverChecksContentTypeAndJpegHeader()
    {
        using var client = new RemoteBooksUploadClient(Endpoint, Token, new Stub((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1 }) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            return Task.FromResult(response);
        }));
        var result = await client.CoverAsync(Actor, Stage, CancellationToken.None);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.Status);
        Assert.Equal("application/json", result.ContentType);
    }

    private static HttpResponseMessage Json(HttpStatusCode status) =>
        new(status) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
