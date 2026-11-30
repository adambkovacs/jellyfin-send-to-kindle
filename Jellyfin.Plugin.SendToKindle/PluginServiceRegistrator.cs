using Jellyfin.Plugin.SendToKindle.BooksUpload;
using Jellyfin.Plugin.SendToKindle.Delivery;
using Jellyfin.Plugin.SendToKindle.Enrichment;
using Jellyfin.Plugin.SendToKindle.LibraryManagement;
using Jellyfin.Plugin.SendToKindle.Settings;
using Jellyfin.Plugin.SendToKindle.WebIntegration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SendToKindle;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        Artwork.ArtworkRegistration.AddArtworkPrivacy(serviceCollection);
        Authors.BookAuthorRegistration.AddBookAuthorProtection(serviceCollection);
        serviceCollection.AddSingleton(_ => new BooksUploadIngress(Environment.GetEnvironmentVariable("BOOKS_UPLOAD_CLIENT_NETWORKS")));
        serviceCollection.AddSingleton(provider => new RemoteBooksUploadClient(
            () => provider.GetRequiredService<IKindleSettingsStore>().Read().BooksUpload
                ?? new BooksUploadSettings
                {
                    BackendUrl = Environment.GetEnvironmentVariable("BOOKS_UPLOAD_BACKEND_URL"),
                    BridgeToken = Environment.GetEnvironmentVariable("BOOKS_UPLOAD_BRIDGE_TOKEN"),
                },
            RemoteDeliveryClient.CreateTransport()));
        serviceCollection.AddSingleton<RemoteDeliveryClient>();
        serviceCollection.AddSingleton<RemoteLibraryOperationsClient>();
        serviceCollection.AddSingleton<ILibraryOperationsClient>(provider => provider.GetRequiredService<RemoteLibraryOperationsClient>());
        serviceCollection.AddSingleton<IKindleSettingsStore, KindleSettingsStore>();
        serviceCollection.AddSingleton(provider => new DeliveryJournal(Path.Combine(
            provider.GetRequiredService<IApplicationPaths>().DataPath, "send-to-kindle", "delivery-journal")));
        serviceCollection.AddSingleton<IBookTrashFence>(provider => provider.GetRequiredService<DeliveryJournal>());
        serviceCollection.AddSingleton<StandaloneSmtpTransport>();
        serviceCollection.AddSingleton<ISmtpConnectionTester>(provider => provider.GetRequiredService<StandaloneSmtpTransport>());
        serviceCollection.AddSingleton<IStandaloneSmtpTransport>(provider => provider.GetRequiredService<StandaloneSmtpTransport>());
        serviceCollection.AddSingleton<GoogleBooksHttpClient>();
        serviceCollection.AddSingleton(provider => new BookEnricher(provider.GetRequiredService<GoogleBooksHttpClient>()));
        serviceCollection.AddSingleton<StandaloneDelivery>();
        serviceCollection.AddSingleton<DeliveryRouter>();
        serviceCollection.AddSingleton<IDeliveryClient>(provider => provider.GetRequiredService<DeliveryRouter>());
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<DeliveryRouter>());

        serviceCollection.AddSingleton<WebIntegrationStatus>();
        serviceCollection.AddSingleton<IWebIntegrationStatus>(provider => provider.GetRequiredService<WebIntegrationStatus>());
        serviceCollection.AddHostedService<FileTransformationRegistrationService>();
    }

    private sealed class GoogleBooksHttpClient() : HttpClient(RemoteDeliveryClient.CreateTransport())
    {
    }
}
