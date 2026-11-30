using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SendToKindle.Controllers;
using Jellyfin.Plugin.SendToKindle.LibraryManagement;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SendToKindle.Tests;

public sealed class BooksManagementControllerTests
{
    private const string BookId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Key = "61a75e41-e39c-4c6a-b35c-b9eb54dfe916";
    private const string ReceiptId = "1fcd2ab5-a644-46ec-9b59-f9320ca06ca7";
    private const string Token = "opaque-test-token";
    private static readonly LibraryReceipt Receipt = new(ReceiptId, BookId, "Sample book", null, "trash", "trashed", "pending", "2026-11-27T20:01:00Z");
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;
    private readonly User _user = new("manager", "test-auth", "test-reset");
    private readonly OperationsStub _operations = new();
    private readonly BooksManagementController _controller;
    private bool _bookVisible = true;
    private bool _userExists = true;
    private int _bookLookups;

    public BooksManagementControllerTests()
    {
        _user.SetPermission(PermissionKind.EnableContentDownloading, false);
        _user.SetPermission(PermissionKind.IsAdministrator, false);
        var library = CreateProxy<ILibraryManager>((method, arguments) =>
        {
            _bookLookups++;
            Assert.Equal(nameof(ILibraryManager.GetItemById), method.Name);
            Assert.Equal(typeof(Book), Assert.Single(method.GetGenericArguments()));
            Assert.Equal(Guid.Parse(BookId), arguments[0]);
            Assert.Same(_user, arguments[1]);
            return _bookVisible ? new Book { Path = Path.Combine(Path.GetTempPath(), "sample.epub") } : null;
        });
        var users = CreateProxy<IUserManager>((method, arguments) =>
        {
            Assert.Equal(nameof(IUserManager.GetUserById), method.Name);
            Assert.Equal(_user.Id, Assert.Single(arguments));
            return _userExists ? _user : null;
        });
        _controller = new BooksManagementController(library, users, _operations)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        Authenticate("False");
    }

    [Fact]
    public void UsesJellyfinsStandardNonElevatedEndpointPolicy()
    {
        var controllerType = typeof(BooksManagementController);
        Assert.Null(Assert.IsType<AuthorizeAttribute>(controllerType.GetCustomAttribute<AuthorizeAttribute>()).Policy);
        Assert.Equal("BooksManagement", controllerType.GetCustomAttribute<RouteAttribute>()?.Template);
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("api-key")]
    [InlineData("missing-api-key-claim")]
    [InlineData("unknown-user")]
    [InlineData("disabled-user")]
    public async Task RejectsNonSessionsBeforeBookLookupOrParsing(string actor)
    {
        switch (actor)
        {
            case "anonymous":
                _controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
                break;
            case "api-key":
                Authenticate("True");
                break;
            case "missing-api-key-claim":
                Authenticate(null);
                break;
            case "unknown-user":
                _userExists = false;
                break;
            case "disabled-user":
                _user.SetPermission(PermissionKind.IsDisabled, true);
                break;
        }

        SetBody("invalid-json");
        AssertError(await _controller.PreviewTrash(BookId, CancellationToken), 401, "unauthorized");
        Assert.Empty(_operations.Calls);
        Assert.Equal(0, _bookLookups);
    }

    [Fact]
    public async Task NonAdminWithoutDownloadPermissionsUsesOnlySessionUser()
    {
        _controller.Request.Headers["X-Jellyfin-User"] = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        _controller.Request.Headers["X-Emby-UserId"] = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        SetBody("{}");

        Assert.Equal(200, Assert.IsType<JsonResult>(await _controller.PreviewTrash(BookId, CancellationToken)).StatusCode);
        Assert.Equal("private, no-store", _controller.Response.Headers.CacheControl.ToString());
        var call = Assert.Single(_operations.Calls);
        Assert.Equal("preview", call.Name);
        Assert.Equal(_user.Id, call.UserId);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"userId\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\"}")]
    [InlineData("{\"confirmationToken\":\"opaque-test-token\"}")]
    public async Task PreviewRejectsRequestFields(string body)
    {
        SetBody(body);
        AssertError(await _controller.PreviewTrash(BookId, CancellationToken), 400, "invalid_request");
        Assert.Empty(_operations.Calls);
        Assert.Equal(0, _bookLookups);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizedBodyIsRejectedEvenWhenLengthIsUnknown(bool hasContentLength)
    {
        SetBody("{}" + new string(' ', 8191), hasContentLength);
        AssertError(await _controller.PreviewTrash(BookId, CancellationToken), 400, "invalid_request");
        Assert.Empty(_operations.Calls);
    }

    [Fact]
    public async Task MaximumSizedBodyIsAccepted()
    {
        SetBody("{}" + new string(' ', 8190));
        Assert.Equal(200, Assert.IsType<JsonResult>(await _controller.PreviewTrash(BookId, CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task NonBookOrInvisibleBookCannotPreviewOrStartATrashOperation()
    {
        _bookVisible = false;
        SetBody("{}");
        AssertError(await _controller.PreviewTrash(BookId, CancellationToken), 404, "unavailable");
        Assert.Empty(_operations.Calls);

        SetBody(TrashBody());
        AssertError(await _controller.Trash(BookId, CancellationToken), 404, "unavailable");
        Assert.Equal("operation", Assert.Single(_operations.Calls).Name);
    }

    [Fact]
    public async Task TrashReplayReachesServiceAfterItemDisappears()
    {
        SetBody(TrashBody());
        Assert.Equal(202, Assert.IsType<JsonResult>(await _controller.Trash(BookId, CancellationToken)).StatusCode);

        _bookVisible = false;
        SetBody(TrashBody());
        Assert.Equal(200, Assert.IsType<JsonResult>(await _controller.Trash(BookId, CancellationToken)).StatusCode);
        Assert.Equal(new[] { "trash", "operation", "trash" }, _operations.Calls.Select(call => call.Name));
        Assert.All(_operations.Calls, call => Assert.Equal(_user.Id, call.UserId));

        SetBody(TrashBody(token: "different-token"));
        AssertError(await _controller.Trash(BookId, CancellationToken), 409, "key_conflict");
    }

    [Fact]
    public async Task StatusAndRestoreNeverLookUpTheSourceItem()
    {
        _bookVisible = false;
        _operations.Previous = Receipt;
        _controller.Request.QueryString = new QueryString("?key=" + Key);
        var status = Assert.IsType<JsonResult>(await _controller.GetOperation(CancellationToken));
        Assert.Equal(Receipt, status.Value);

        _controller.Request.QueryString = QueryString.Empty;
        Assert.Equal(Receipt, Assert.IsType<JsonResult>(await _controller.GetReceipt(ReceiptId, CancellationToken)).Value);
        SetBody("{\"idempotencyKey\":\"" + Key + "\"}");
        Assert.Equal(202, Assert.IsType<JsonResult>(await _controller.Restore(ReceiptId, CancellationToken)).StatusCode);
        Assert.Equal(0, _bookLookups);
    }

    [Fact]
    public async Task TrashRejectsNonCanonicalIdsAndExtraOrRepeatedFields()
    {
        SetBody(TrashBody());
        AssertError(await _controller.Trash(BookId.ToUpperInvariant(), CancellationToken), 400, "invalid_request");

        SetBody(TrashBody(Key.ToUpperInvariant()));
        AssertError(await _controller.Trash(BookId, CancellationToken), 400, "invalid_request");
        SetBody(TrashBody(Key.Replace("4c6a", "5c6a", StringComparison.Ordinal)));
        AssertError(await _controller.Trash(BookId, CancellationToken), 400, "invalid_request");
        SetBody(TrashBody(Key.Replace("b35c", "735c", StringComparison.Ordinal)));
        AssertError(await _controller.Trash(BookId, CancellationToken), 400, "invalid_request");
        SetBody(TrashBody().Insert(1, "\"confirmationToken\":\"shadowed\","));
        AssertError(await _controller.Trash(BookId, CancellationToken), 400, "invalid_request");
        SetBody(TrashBody().Insert(1, "\"userId\":\"forged\","));
        AssertError(await _controller.Trash(BookId, CancellationToken), 400, "invalid_request");
        Assert.Empty(_operations.Calls);
    }

    [Theory]
    [InlineData("?cursor=")]
    [InlineData("?cursor=a&cursor=b")]
    [InlineData("?cursor=a&userId=forged")]
    public async Task ListRejectsInvalidOrUnexpectedQuery(string query)
    {
        _controller.Request.QueryString = new QueryString(query);
        AssertError(await _controller.ListTrash(CancellationToken), 400, "invalid_request");
        Assert.Empty(_operations.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?key=wrong")]
    [InlineData("?key=" + Key + "&key=" + Key)]
    [InlineData("?key=" + Key + "&userId=forged")]
    public async Task OperationRejectsInvalidAndUnexpectedQuery(string query)
    {
        _controller.Request.QueryString = new QueryString(query);
        AssertError(await _controller.GetOperation(CancellationToken), 400, "invalid_request");
        Assert.Empty(_operations.Calls);
    }

    private void AssertError(IActionResult result, int status, string code)
    {
        var error = Assert.IsType<JsonResult>(result);
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(code, JsonSerializer.SerializeToElement(error.Value).GetProperty("error").GetString());
        Assert.Equal("private, no-store", _controller.Response.Headers.CacheControl.ToString());
    }

    private void SetBody(string body, bool hasContentLength = true)
    {
        _controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        _controller.Request.ContentType = "application/json";
        _controller.Request.ContentLength = hasContentLength ? _controller.Request.Body.Length : null;
    }

    private static string TrashBody(string key = Key, string token = Token) =>
        JsonSerializer.Serialize(new { confirmationToken = token, idempotencyKey = key });

    private void Authenticate(string? isApiKey)
    {
        List<Claim> claims = [new Claim("Jellyfin-UserId", _user.Id.ToString("N"))];
        if (isApiKey is not null)
        {
            claims.Add(new Claim("Jellyfin-IsApiKey", isApiKey));
        }

        _controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    private static T CreateProxy<T>(Func<MethodInfo, object?[], object?> invoke) where T : class
    {
        T proxy = DispatchProxy.Create<T, SendToKindleControllerTests.StubProxy>();
        ((SendToKindleControllerTests.StubProxy)(object)proxy).Handler = invoke;
        return proxy;
    }

    private sealed class OperationsStub : ILibraryOperationsClient
    {
        public List<(string Name, Guid UserId)> Calls { get; } = [];

        public LibraryReceipt? Previous { get; set; }

        public Task<LibraryCapabilities> GetCapabilitiesAsync(Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult(new LibraryCapabilities(["books.manage"]));

        public Task<TrashPreview> PreviewTrashAsync(Guid userId, Guid bookId, CancellationToken cancellationToken)
        {
            Calls.Add(("preview", userId));
            return Task.FromResult(new TrashPreview(BookId, Receipt.Title, Receipt.Author, Token, "2026-11-27T20:05:00Z"));
        }

        public Task<LibrarySubmission> TrashAsync(Guid userId, Guid bookId, string confirmationToken, Guid key, CancellationToken cancellationToken)
        {
            Calls.Add(("trash", userId));
            Assert.Equal(Guid.Parse(Key), key);
            if (confirmationToken != Token)
            {
                throw new LibraryOperationException(409, "key_conflict");
            }

            bool replay = Previous is not null;
            Previous = Receipt;
            return Task.FromResult(new LibrarySubmission(Receipt, replay));
        }

        public Task<TrashPage> ListTrashAsync(Guid userId, string? cursor, CancellationToken cancellationToken)
        {
            Calls.Add(("list", userId));
            return Task.FromResult(new TrashPage([Receipt], null));
        }

        public Task<LibraryReceipt> GetReceiptAsync(Guid userId, Guid receiptId, CancellationToken cancellationToken)
        {
            Calls.Add(("receipt", userId));
            Assert.Equal(Guid.Parse(ReceiptId), receiptId);
            return Task.FromResult(Receipt);
        }

        public Task<LibraryReceipt> GetOperationAsync(Guid userId, Guid key, CancellationToken cancellationToken)
        {
            Calls.Add(("operation", userId));
            Assert.Equal(Guid.Parse(Key), key);
            return Task.FromResult(Previous ?? throw new LibraryOperationException(404, "unavailable"));
        }

        public Task<LibrarySubmission> RestoreAsync(Guid userId, Guid receiptId, Guid key, CancellationToken cancellationToken)
        {
            Calls.Add(("restore", userId));
            Assert.Equal(Guid.Parse(ReceiptId), receiptId);
            Assert.Equal(Guid.Parse(Key), key);
            return Task.FromResult(new LibrarySubmission(Receipt with { Operation = "restore", Status = "restored" }, false));
        }
    }
}
