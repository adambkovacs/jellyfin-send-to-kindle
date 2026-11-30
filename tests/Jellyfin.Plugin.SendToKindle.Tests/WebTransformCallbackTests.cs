using Jellyfin.Plugin.SendToKindle.WebIntegration;

namespace Jellyfin.Plugin.SendToKindle.Tests;

public sealed class WebTransformCallbackTests
{
    [Fact]
    public void Transform_InsertsClientBeforeBodyEnd()
    {
        const string input = "<html><body><main>Jellyfin</main></body></html>";

        string result = WebTransformCallback.Transform(new WebTransformPayload { Contents = input });

        Assert.Contains("data-send-to-kindle-client", result, StringComparison.Ordinal);
        Assert.True(
            result.IndexOf("data-send-to-kindle-client", StringComparison.Ordinal)
            < result.IndexOf("</body>", StringComparison.Ordinal));
    }

    [Fact]
    public void Transform_DoesNotInjectTwice()
    {
        const string input = "<html><body></body></html>";

        string once = WebTransformCallback.Transform(new WebTransformPayload { Contents = input });
        string twice = WebTransformCallback.Transform(new WebTransformPayload { Contents = once });

        Assert.Equal(once, twice);
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void EarlyScriptsFollowIndependentFeatureFlags(bool artworkPrivacy, bool bookAuthors)
    {
        const string input = "<html><head><meta charset='utf-8'></head><body></body></html>";
        var result = WebTransformCallback.Transform(new WebTransformPayload { Contents = input }, artworkPrivacy, bookAuthors);
        var head = result[..result.IndexOf("</head>", StringComparison.Ordinal)];
        Assert.Equal(artworkPrivacy, head.Contains("data-private-artwork-client", StringComparison.Ordinal));
        Assert.Equal(bookAuthors, head.Contains("data-book-author-client", StringComparison.Ordinal));
        Assert.Equal(bookAuthors, head.Contains("data-books-author-initials", StringComparison.Ordinal));
        Assert.Equal(result, WebTransformCallback.Transform(new WebTransformPayload { Contents = result }, artworkPrivacy, bookAuthors));
    }
}
