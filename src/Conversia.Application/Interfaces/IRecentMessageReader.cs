using Conversia.Application.Assistant;

namespace Conversia.Application.Interfaces;

/// <summary>Bounded read of the latest messages of a conversation, ordered oldest to newest.</summary>
public interface IRecentMessageReader
{
    Task<IReadOnlyList<DetectorMessage>> ListRecentAsync(Guid conversationId, int take, CancellationToken cancellationToken = default);
}
