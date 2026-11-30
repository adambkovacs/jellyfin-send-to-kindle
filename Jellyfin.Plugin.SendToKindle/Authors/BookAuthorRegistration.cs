using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SendToKindle.Authors;

public static class BookAuthorRegistration
{
    public static bool Enabled { get; } = bool.TryParse(
        Environment.GetEnvironmentVariable("BOOKS_AUTHOR_PROTECTION_ENABLED"), out bool value) && value;

    public static void AddBookAuthorProtection(IServiceCollection services) => AddBookAuthorProtection(services, Enabled);

    internal static void AddBookAuthorProtection(IServiceCollection services, bool enabled)
    {
        if (!enabled) return;
        services.AddScoped<BookAuthorDtoFilter>();
        // Artwork projects the value before calling next; authors must receive that projected value.
        services.Configure<MvcOptions>(options => options.Filters.AddService<BookAuthorDtoFilter>(int.MaxValue));
    }
}
