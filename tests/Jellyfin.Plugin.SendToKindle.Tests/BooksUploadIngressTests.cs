using System.Net;
using Jellyfin.Plugin.SendToKindle.BooksUpload;
using Xunit;

namespace Jellyfin.Plugin.SendToKindle.Tests;

public sealed class BooksUploadIngressTests
{
    [Theory]
    [InlineData("192.0.2.42", "192.0.2.0/24", true)]
    [InlineData("::ffff:192.0.2.42", "192.0.2.0/24", true)]
    [InlineData("198.51.100.1", "192.0.2.0/24", false)]
    [InlineData("192.0.2.42", "", false)]
    [InlineData("192.0.2.42", "192.0.2.0/24,bad", false)]
    public void UsesOnlyConfiguredNetworks(string address, string networks, bool allowed) =>
        Assert.Equal(allowed, new BooksUploadIngress(networks).Allows(IPAddress.Parse(address)));
}
