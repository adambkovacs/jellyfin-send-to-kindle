using System.Reflection;

namespace Jellyfin.Plugin.SendToKindle.WebIntegration;

public static class WebTransformCallback
{
    private const string Marker = "data-send-to-kindle-client";
    private static readonly Lazy<string> ClientScript = new(LoadClientScript);

    public static string Transform(WebTransformPayload payload) =>
        Transform(payload, Artwork.ArtworkRegistration.Enabled, Authors.BookAuthorRegistration.Enabled);

    internal static string Transform(WebTransformPayload payload, bool artworkPrivacy, bool bookAuthors)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Contents.Contains(Marker, StringComparison.Ordinal))
        {
            return payload.Contents;
        }

        string contents = payload.Contents;
        if (artworkPrivacy)
            contents = InsertEarlyScript(contents, "data-private-artwork-client", "artwork");
        if (bookAuthors)
            contents = InsertEarlyScript(contents, "data-book-author-client", "authors");

        string script = $"<script {Marker}=\"true\">{ClientScript.Value}</script>";
        int bodyEnd = contents.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return bodyEnd < 0
            ? contents + script
            : contents.Insert(bodyEnd, script);
    }

    private static string InsertEarlyScript(string contents, string marker, string resource)
    {
        using Stream stream = typeof(Plugin).Assembly.GetManifestResourceStream($"{typeof(Plugin).Namespace}.Web.{resource}.js")
            ?? throw new InvalidOperationException($"Embedded {resource} client was not found.");
        using StreamReader reader = new(stream);
        string script = $"<script {marker}=\"true\">{reader.ReadToEnd()}</script>";
        int head = contents.IndexOf("<head", StringComparison.OrdinalIgnoreCase);
        int headEnd = head < 0 ? -1 : contents.IndexOf('>', head);
        return headEnd < 0 ? script + contents : contents.Insert(headEnd + 1, script);
    }

    private static string LoadClientScript()
    {
        Assembly assembly = typeof(WebTransformCallback).Assembly;
        string resourceName = $"{typeof(Plugin).Namespace}.Web.client.js";
        using Stream stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' was not found.");
        using StreamReader reader = new(stream);
        string send = reader.ReadToEnd();
        using Stream libraryStream = assembly.GetManifestResourceStream($"{typeof(Plugin).Namespace}.Web.library.js")
            ?? throw new InvalidOperationException("Embedded library client was not found.");
        using StreamReader libraryReader = new(libraryStream);
        return send + "\n" + libraryReader.ReadToEnd();
    }
}
