using Microsoft.Extensions.Caching.Memory;
namespace ProyectAPI.Services;

// Shared across Hub instances; the single local server has a bounded set of locks.
public sealed class ChatSendCoordinator(TimeProvider clock) : IDisposable
{
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SemaphoreSlim[] conversationGates = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly MemoryCache windows = new(new MemoryCacheOptions());
    public SemaphoreSlim Gate(string userId) => gates[(uint)StringComparer.Ordinal.GetHashCode(userId) % gates.Length];
    public SemaphoreSlim ConversationGate(string conversationId) => conversationGates[(uint)StringComparer.Ordinal.GetHashCode(conversationId) % conversationGates.Length];
    public void Consume(string userId)
    {
        var now = clock.GetUtcNow();
        var queue = windows.GetOrCreate(userId, entry =>
        {
            entry.SlidingExpiration = TimeSpan.FromSeconds(20);
            return new Queue<DateTimeOffset>();
        })!;
        while (queue.TryPeek(out var time) && now - time >= TimeSpan.FromSeconds(10)) queue.Dequeue();
        if (queue.Count >= 20)
            throw new ChatOperationException("rate_limited", "Límite de mensajes alcanzado. Intenta nuevamente en unos segundos.", 429,
                Math.Max(1, (int)Math.Ceiling((queue.Peek().AddSeconds(10) - now).TotalSeconds)));
        queue.Enqueue(now);
    }
    public void Dispose()
    {
        windows.Dispose();
        foreach (var gate in gates.Concat(conversationGates)) gate.Dispose();
    }
}
