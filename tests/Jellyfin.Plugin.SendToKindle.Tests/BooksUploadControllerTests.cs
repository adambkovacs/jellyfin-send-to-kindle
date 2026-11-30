using System.Net;
using System.Reflection;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SendToKindle.Artwork;
using Jellyfin.Plugin.SendToKindle.BooksUpload;
using Jellyfin.Plugin.SendToKindle.Controllers;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.SendToKindle.Tests;

public sealed class BooksUploadControllerTests
{
    [Theory]
    [InlineData("valid", 200)]
    [InlineData("api-key", 401)]
    [InlineData("revoked", 401)]
    [InlineData("disabled", 401)]
    [InlineData("no-header", 401)]
    [InlineData("query-token", 400)]
    [InlineData("public-source", 403)]
    [InlineData("missing-origin", 403)]
    public async Task AppliesSessionAndIngressBeforeContactingBackend(string scenario, int status)
    {
        var user = new User("reader", "test", "test");
        user.SetPermission(PermissionKind.IsDisabled, scenario == "disabled");
        var device = new Device(user.Id, "browser", "1", "browser", "fixture");
        var users = Proxy<IUserManager>((_, _) => user);
        var devices = Proxy<IDeviceManager>((_, args) =>
        {
            var query = (DeviceQuery)args[0]!;
            return new QueryResult<Device>(scenario != "revoked" && query.AccessToken == device.AccessToken ? [device] : []);
        });
        using var sessions = new ArtworkSessions(devices, users);
        var transport = new RecordingTransport(user.Id);
        using var client = new RemoteBooksUploadClient("https://upload.example.invalid", new string('a', 64), transport);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new("Jellyfin-UserId", user.Id.ToString("N")), new("Jellyfin-Token", device.AccessToken),
                    new("Jellyfin-IsApiKey", (scenario == "api-key").ToString())], "fixture"))
        };
        if (scenario != "no-header") http.Request.Headers.Authorization = "MediaBrowser Token=fixture";
        if (scenario == "query-token") http.Request.QueryString = new QueryString("?api_key=fixture");
        http.Connection.RemoteIpAddress = IPAddress.Parse(scenario == "public-source" ? "198.51.100.1" : "192.0.2.1");
        var controller = new BooksUploadController(sessions, new BooksUploadIngress("192.0.2.0/24"), client)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var result = scenario == "missing-origin"
            ? await controller.Commit(Guid.NewGuid().ToString("D"), CancellationToken.None)
            : await controller.Receipt(Guid.NewGuid().ToString("D"), CancellationToken.None);

        if (status == 200)
            Assert.IsType<FileContentResult>(result);
        else
            Assert.Equal(status, Assert.IsType<JsonResult>(result).StatusCode);
        Assert.Equal(status == 200 ? 1 : 0, transport.Calls);
        Assert.Equal("private, no-store", http.Response.Headers.CacheControl);
    }

    private static T Proxy<T>(Func<MethodInfo, object?[], object?> invoke) where T : class
    {
        var proxy = DispatchProxy.Create<T, TestProxy>();
        ((TestProxy)(object)proxy).Handler = invoke;
        return proxy;
    }

    public class TestProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> Handler { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            Handler(targetMethod!, args ?? []);
    }

    private sealed class RecordingTransport(Guid userId) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(userId.ToString("N"), Assert.Single(request.Headers.GetValues("X-Jellyfin-User")));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
