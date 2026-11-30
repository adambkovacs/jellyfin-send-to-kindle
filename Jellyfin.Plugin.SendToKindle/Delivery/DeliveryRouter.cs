using System.Text.Json;
using System.Threading.Channels;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SendToKindle.LibraryManagement;
using Jellyfin.Plugin.SendToKindle.Settings;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SendToKindle.Delivery;

internal sealed class DeliveryRouter(
    IKindleSettingsStore settingsStore,
    IUserManager userManager,
    RemoteDeliveryClient remote,
    StandaloneDelivery standalone,
    DeliveryJournal journal,
    ILogger<DeliveryRouter> logger,
    RemoteLibraryOperationsClient? libraryOperations = null) : BackgroundService, IDeliveryClient
{
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    public Task<DeliveryOptions> GetOptionsAsync(Guid userId, Guid bookId, CancellationToken cancellationToken)
    {
        var settings = ReadSettings();
        if (settings.Mode == DeliveryMode.Smtp)
        {
            return Task.FromResult(standalone.Options(settings, userId, bookId));
        }

        RequireServiceUser(userId);
        return remote.GetOptionsAsync(userId, bookId, cancellationToken);
    }

    public async Task<DeliverySubmission> SubmitAsync(
        Guid userId, Guid bookId, string deviceId, string format, Guid idempotencyKey, CancellationToken cancellationToken)
    {
        if (deviceId.Length > 256 || format.Length > 64)
        {
            throw new DeliveryException(400, "invalid_request");
        }

        var request = new DeliveryRequest(userId, bookId, deviceId, format, idempotencyKey);
        var pinned = ReadJournal(() => journal.FindByKey(userId, idempotencyKey));
        var settings = pinned is null ? ReadSettings() : null;
        DeliveryMode mode = pinned?.Mode ?? settings!.Mode;
        if (mode == DeliveryMode.Service)
        {
            RequireServiceUser(userId);
        }
        else if (settings is not null && libraryOperations is not null
                 && ReadJournal(() => journal.FindInactive(bookId)) is { } interrupted)
        {
            standalone.ValidateRequest(settings, request);
            try
            {
                await libraryOperations.RecoverTrashAsync(journal, interrupted).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsStorageError(exception))
            {
                throw new DeliveryException(503, "unavailable");
            }
        }

        Action? validate = mode == DeliveryMode.Smtp && settings is not null
            ? () => standalone.ValidateRequest(settings, request)
            : null;
        var (entry, isReplay) = ReadJournal(() => journal.Reserve(request, mode, validate));
        if (entry.Mode == DeliveryMode.Smtp)
        {
            // Replays return their original receipt even if that device is now disabled.
            if (entry.Status == DeliveryStatus.Queued)
            {
                _wake.Writer.TryWrite(true);
            }

            return new DeliverySubmission(entry.Receipt, isReplay);
        }

        // Another request could have pinned this key to the service while settings changed.
        RequireServiceUser(userId);
        var submission = await remote.SubmitAsync(userId, bookId, deviceId, format, idempotencyKey, cancellationToken)
            .ConfigureAwait(false);
        ReadJournal(() =>
        {
            journal.SetRemoteJobId(entry, Guid.Parse(submission.Receipt.JobId));
            return true;
        });
        return submission;
    }

    public Task<DeliveryReceipt> GetStatusAsync(Guid userId, Guid jobId, CancellationToken cancellationToken)
    {
        var entry = ReadJournal(() => journal.FindByJobId(userId, jobId));
        if (entry?.Mode == DeliveryMode.Smtp)
        {
            standalone.VerifyBookAccess(userId, entry.Request.BookId);
            return Task.FromResult(entry.Receipt);
        }

        if (entry?.Mode == DeliveryMode.Service || ReadSettings().Mode == DeliveryMode.Service)
        {
            RequireServiceUser(userId);
            return remote.GetStatusAsync(userId, jobId, cancellationToken);
        }

        throw new DeliveryException(404, "unavailable");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _wake.Writer.TryWrite(true);
        await foreach (bool _ in _wake.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                foreach (DeliveryEntry entry in journal.GetQueued())
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    await standalone.ProcessAsync(entry, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (IsStorageError(exception))
            {
                logger.LogWarning("The Send to Kindle delivery journal is unavailable.");
                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken).ConfigureAwait(false);
                _wake.Writer.TryWrite(true);
            }
        }
    }

    private void RequireServiceUser(Guid userId)
    {
        var user = userManager.GetUserById(userId);
        if (user is null || user.HasPermission(PermissionKind.IsDisabled)
            || !user.HasPermission(PermissionKind.EnableContentDownloading)
            || !ServiceUserAllowed(userId, user.HasPermission(PermissionKind.IsAdministrator),
                Environment.GetEnvironmentVariable("KINDLE_DELIVERY_ALLOWED_USER_IDS")))
        {
            throw new DeliveryException(403, "forbidden");
        }
    }

    internal static bool ServiceUserAllowed(Guid userId, bool administrator, string? configuredUsers) =>
        administrator || (configuredUsers ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(value => Guid.TryParse(value, out Guid allowed) && allowed == userId);

    private KindleSettings ReadSettings() => ReadJournal(settingsStore.Read);

    private static T ReadJournal<T>(Func<T> operation)
    {
        try
        {
            return operation();
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            throw new DeliveryException(503, "unavailable");
        }
    }

    private static bool IsStorageError(Exception exception) =>
        exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException;
}
