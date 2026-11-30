namespace Jellyfin.Plugin.SendToKindle.Delivery;

public interface IBookTrashFence
{
    IDisposable? TryAcquire(BookTrashRequest request);

    BookTrashRequest? FindInactive(Guid bookId);

    void Complete(BookTrashRequest request);
}

public sealed record BookTrashRequest(Guid Actor, Guid Book, Guid Key, string Backend);
