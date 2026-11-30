// Session event subscriptions and periodic message types adapted from Jellyfin 12.4's
// Jellyfin.Api/WebSocketListeners/SessionInfoWebSocketListener.cs (Jellyfin contributors; see upstream LICENSE).
using System.Runtime.CompilerServices;
using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SendToKindle.Authors;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Security;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SendToKindle.Artwork;

public sealed record SessionProjectionOptions(bool ArtworkPrivacy, bool BookAuthors);

public sealed class ArtworkSessionListener : BasePeriodicWebSocketListener<IEnumerable<SessionInfoDto>, WebSocketListenerState>, IWebSocketListener
{
    private readonly ISessionManager _sessions;
    private readonly ILibraryManager _library;
    private readonly IDeviceManager _devices;
    private readonly IUserManager _users;
    private readonly IAuthenticationManager _keys;
    private readonly INetworkManager _network;
    private readonly ArtworkSessions _artworkSessions;
    private readonly SessionProjectionOptions _options;
    private readonly ConditionalWeakTable<IWebSocketConnection, object> _headerConnections = new();

    public ArtworkSessionListener(ILogger<ArtworkSessionListener> logger, ISessionManager sessions, ILibraryManager library,
        IDeviceManager devices, IUserManager users, IAuthenticationManager keys, INetworkManager network, ArtworkSessions artworkSessions,
        SessionProjectionOptions? options = null)
        : base(logger)
    {
        (_sessions, _library, _devices, _users, _keys, _network, _artworkSessions) =
            (sessions, library, devices, users, keys, network, artworkSessions);
        _options = options ?? new(ArtworkPrivacy: true, BookAuthors: false);
        sessions.SessionStarted += Forced;
        sessions.SessionEnded += Forced;
        sessions.PlaybackStart += Forced;
        sessions.PlaybackStopped += Forced;
        sessions.PlaybackProgress += Progress;
        sessions.CapabilitiesChanged += Forced;
        sessions.SessionActivity += Activity;
    }

    protected override SessionMessageType Type => SessionMessageType.Sessions;
    protected override SessionMessageType StartType => SessionMessageType.SessionsStart;
    protected override SessionMessageType StopType => SessionMessageType.SessionsStop;

    // Jellyfin's WebSocket manager supplies the real upgrade request separately from the captured token.
    Task IWebSocketListener.ProcessWebSocketConnectedAsync(IWebSocketConnection connection, HttpContext httpContext)
    {
        if (!_options.ArtworkPrivacy) return Task.CompletedTask;
        var auth = connection.AuthorizationInfo;
        var device = _artworkSessions.HeaderSession(httpContext);
        if (device is not null && auth.IsAuthenticated && !auth.IsApiKey && auth.UserId == device.UserId
            && string.Equals(auth.Token, device.AccessToken, StringComparison.Ordinal))
            _headerConnections.GetValue(connection, static _ => new object());
        return Task.CompletedTask;
    }

    protected override void Start(WebSocketMessageInfo message)
    {
        if (message.Connection.AuthorizationInfo.User is null && !message.Connection.AuthorizationInfo.IsApiKey)
            throw new AuthenticationException("Authentication is required for session updates.");
        base.Start(message);
    }

    // Artwork privacy needs a specific recipient. Author-only mode preserves the native fallback.
    protected override Task<IEnumerable<SessionInfoDto>> GetDataToSend() => Task.FromResult(_options.ArtworkPrivacy
        ? Enumerable.Empty<SessionInfoDto>()
        : ProjectAuthors(_sessions.Sessions.Select(_sessions.ToSessionInfoDto)));

    protected override async Task<IEnumerable<SessionInfoDto>> GetDataToSendForConnection(IWebSocketConnection connection)
    {
        var auth = connection.AuthorizationInfo;
        var sessions = _sessions.Sessions;
        if (!_options.ArtworkPrivacy)
        {
            // Match Jellyfin 12.4's recipient selection when only book-author projection is enabled.
            if (auth?.User is { } user && !auth.IsApiKey && !user.HasPermission(PermissionKind.IsAdministrator))
                sessions = sessions.Where(session => session.UserId == user.Id || session.ContainsUser(user.Id));
            return ProjectAuthors(sessions.Select(_sessions.ToSessionInfoDto));
        }

        if (!auth.IsAuthenticated || !auth.HasToken) return [];
        Jellyfin.Database.Implementations.Entities.User? viewer = null;
        if (auth.IsApiKey)
        {
            // Valid API integrations retain their normal session summaries. An API key never grants private artwork.
            if (!(await _keys.GetApiKeys().ConfigureAwait(false)).Any(key => key.AccessToken == auth.Token)) return [];
        }
        else
        {
            var device = _devices.GetDevices(new DeviceQuery { AccessToken = auth.Token, UserId = auth.UserId }).Items.SingleOrDefault();
            var user = device is null ? null : _users.GetUserById(device.UserId);
            if (user is null || user.HasPermission(PermissionKind.IsDisabled)) return [];
            var local = connection.RemoteEndPoint is { } ip && _network.IsInLocalNetwork(ip);
            if (!local && !user.HasPermission(PermissionKind.EnableRemoteAccess)) return [];
            if (!user.HasPermission(PermissionKind.IsAdministrator))
            {
                if (!user.IsParentalScheduleAllowed()) return [];
                sessions = sessions.Where(session => session.UserId == user.Id || session.ContainsUser(user.Id));
            }
            if (_headerConnections.TryGetValue(connection, out _)) viewer = user;
        }

        var projection = new ArtworkDtoFilter.Projection(_library,
            () => Task.FromResult(viewer is null ? null : new ArtworkViewer(viewer)));
        var safe = (IEnumerable<SessionInfoDto>)await projection.ApplyAsync(sessions.Select(_sessions.ToSessionInfoDto)).ConfigureAwait(false);
        return ProjectAuthors(safe);
    }

    private IEnumerable<SessionInfoDto> ProjectAuthors(IEnumerable<SessionInfoDto> sessions) => _options.BookAuthors
        ? (IEnumerable<SessionInfoDto>)new BookAuthorDtoFilter.Projection(_library).Apply(sessions)
        : sessions;

    private void Forced(object? sender, EventArgs args) => SendData(true);
    private void Activity(object? sender, SessionEventArgs args) => SendData(false);
    private void Progress(object? sender, PlaybackProgressEventArgs args) => SendData(!args.IsAutomated);

    protected override async ValueTask DisposeAsyncCore()
    {
        _sessions.SessionStarted -= Forced;
        _sessions.SessionEnded -= Forced;
        _sessions.PlaybackStart -= Forced;
        _sessions.PlaybackStopped -= Forced;
        _sessions.PlaybackProgress -= Progress;
        _sessions.CapabilitiesChanged -= Forced;
        _sessions.SessionActivity -= Activity;
        await base.DisposeAsyncCore().ConfigureAwait(false);
    }
}
