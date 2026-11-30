using Jellyfin.Plugin.SendToKindle.Authors;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SendToKindle.Artwork;

public static class ArtworkRegistration
{
    // Both server registration and Web injection use the same startup setting.
    public static bool Enabled { get; } = bool.TryParse(Environment.GetEnvironmentVariable("BOOKS_ARTWORK_PRIVACY_ENABLED"), out bool value) && value;

    internal sealed class ListenerRegistration;

    public static void AddArtworkPrivacy(IServiceCollection services) => AddArtworkPrivacy(services, Enabled, BookAuthorRegistration.Enabled);

    internal static void AddArtworkPrivacy(IServiceCollection services, bool enabled, bool bookAuthors = false)
    {
        // MVC discovers the session controller even in an installation with the feature disabled.
        services.AddSingleton<ArtworkSessions>();
        if (enabled || bookAuthors)
        {
            services.AddScoped<ArtworkRequestAuthority>();
            AddSessionProjection(services, enabled, bookAuthors);
        }
        if (!enabled) return;
        services.AddScoped<ArtworkFilter>();
        services.AddScoped<ArtworkDtoFilter>();
        services.Configure<MvcOptions>(options =>
        {
            options.Filters.AddService<ArtworkFilter>(int.MinValue);
            options.Filters.AddService<ArtworkDtoFilter>(int.MaxValue - 1);
        });
    }

    private static void AddSessionProjection(IServiceCollection services, bool artworkPrivacy, bool bookAuthors)
    {
        services.AddSingleton(new SessionProjectionOptions(artworkPrivacy, bookAuthors));
        // Jellyfin 12.4 registers this periodic sender before loading plugin registrators. All other
        // listeners (session control, jobs and logs) retain their original descriptors and ordering.
        int replacements = 0;
        for (int index = 0; index < services.Count; index++)
        {
            var descriptor = services[index];
            if (descriptor.ServiceType == typeof(IWebSocketListener) && !descriptor.IsKeyedService
                && descriptor.ImplementationType?.FullName == "Jellyfin.Api.WebSocketListeners.SessionInfoWebSocketListener")
            {
                services[index] = ServiceDescriptor.Singleton<IWebSocketListener, ArtworkSessionListener>();
                replacements++;
            }
        }
        // PluginManager catches exceptions from plugin registrators. Validate during host startup so an incompatible
        // server cannot continue serving session frames with the privacy feature explicitly enabled.
        services.AddOptions<ListenerRegistration>().Validate(_ => replacements == 1,
            "Book artwork session projection requires exactly one Jellyfin 12.4 session WebSocket listener.").ValidateOnStart();
    }
}
