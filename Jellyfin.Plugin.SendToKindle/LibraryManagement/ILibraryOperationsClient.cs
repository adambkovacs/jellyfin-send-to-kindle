using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Jellyfin.Plugin.SendToKindle.LibraryManagement;

public interface ILibraryOperationsClient
{
    Task<LibraryCapabilities> GetCapabilitiesAsync(Guid userId, CancellationToken cancellationToken);

    Task<TrashPreview> PreviewTrashAsync(Guid userId, Guid bookId, CancellationToken cancellationToken);

    Task<LibrarySubmission> TrashAsync(Guid userId, Guid bookId, string confirmationToken, Guid key, CancellationToken cancellationToken);

    Task<TrashPage> ListTrashAsync(Guid userId, string? cursor, CancellationToken cancellationToken);

    Task<LibraryReceipt> GetReceiptAsync(Guid userId, Guid receiptId, CancellationToken cancellationToken);

    Task<LibraryReceipt> GetOperationAsync(Guid userId, Guid key, CancellationToken cancellationToken);

    Task<LibrarySubmission> RestoreAsync(Guid userId, Guid receiptId, Guid key, CancellationToken cancellationToken);
}

public sealed record LibraryCapabilities(string[] Capabilities);

public sealed record TrashPreview(string BookId, string Title, string? Author, string ConfirmationToken, string ExpiresAt);

public sealed record LibraryReceipt(
    string ReceiptId, string BookId, string Title, string? Author, string Operation, string Status, string Indexing, string UpdatedAt);

public sealed record TrashPage(LibraryReceipt[] Items, string? NextCursor);

public sealed record LibrarySubmission(LibraryReceipt Receipt, bool IsReplay);

internal sealed class LibraryOperationException(int statusCode, string error) : Exception(error)
{
    public int StatusCode { get; } = statusCode;

    public string Error { get; } = error;
}

internal static class LibraryOperationsWire
{
    public const int MaxRequestBytes = 8 * 1024;
    public const int MaxCursorLength = 2048;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
    };

    public static bool TryBookId(string? value, out Guid id) =>
        Guid.TryParseExact(value, "N", out id) && id != Guid.Empty && value == id.ToString("N");

    public static bool TryUuidV4(string? value, out Guid id) =>
        Guid.TryParseExact(value, "D", out id) && value is { Length: 36 } && value == id.ToString("D")
        && value[14] == '4' && value[19] is '8' or '9' or 'a' or 'b';

    public static bool IsOpaqueValue([NotNullWhen(true)] string? value, int maxLength) =>
        value is { Length: > 0 } && value.Length <= maxLength
        && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);
}
