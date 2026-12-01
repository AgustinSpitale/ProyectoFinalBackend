using MongoDB.Bson;
using ProyectAPI.DTOs;
using ProyectAPI.Models;
using ProyectAPI.Repositories;
using ProyectAPI.Services;

sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T12:00:00Z");
    public override DateTimeOffset GetUtcNow() => Now;
}
sealed class TestPublisher : IChatPublisher
{
    public readonly List<(string[] Users, ChatMessageDto Message)> Messages = [];
    public readonly List<(string User, ChatReadState State)> Reads = [];
    public bool Fail;
    public Task MessageAsync(string[] users, ChatMessageDto message, CancellationToken ct)
    {
        if (Fail) throw new IOException("Injected publication failure");
        lock (Messages) Messages.Add((users, message));
        return Task.CompletedTask;
    }
    public Task ReadAsync(string userId, ChatReadState state, CancellationToken ct)
    { lock (Reads) Reads.Add((userId, state)); return Task.CompletedTask; }
}
sealed class TestUsers(params string[] ids) : IUserRepository
{
    public Task<User?> GetByIdAsync(string id, CancellationToken ct) => Task.FromResult(ids.Contains(id) ? new User { Id = id, Username = "player-" + id, PasswordHash = "must-not-leak", Email = "private@example.invalid" } : null);
    public Task<bool> ExistsByEmailAsync(string email, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> ExistsByUsernameAsync(string name, CancellationToken ct) => throw new NotSupportedException();
    public Task<User> CreateAsync(User user, CancellationToken ct) => throw new NotSupportedException();
    public Task<User?> GetByEmailAsync(string email, CancellationToken ct) => throw new NotSupportedException();
    public Task<User?> GetByUsernameAsync(string name, CancellationToken ct) => throw new NotSupportedException();
    public Task<List<User>> GetAllAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<List<InviteeDto>> SearchInviteesAsync(string name, CancellationToken ct) => throw new NotSupportedException();
    public Task UpdateAsync(User user, CancellationToken ct) => throw new NotSupportedException();
}
sealed class TestChatRepository : IChatRepository
{
    public Func<ChatMessage, Task>? BeforeInsert;
    private readonly object sync = new();
    private readonly List<ChatConversation> chats = [];
    private readonly Dictionary<string, ChatReadMarker> markers = [];
    public readonly List<ChatMessage> Messages = [];
    public async Task<ChatConversation> OpenAsync(ChatConversation chat, CancellationToken ct)
    {
        await Task.Yield();
        lock (sync)
        {
            var existing = chats.SingleOrDefault(x => x.ParticipantKey == chat.ParticipantKey);
            if (existing is not null) return existing;
            chats.Add(chat);
            return chat;
        }
    }
    public Task<ChatConversation?> GetAsync(string id, CancellationToken ct) { lock (sync) return Task.FromResult(chats.SingleOrDefault(x => x.Id == id)); }
    public Task<List<ChatConversation>> ListAsync(string userId, ChatCursor? cursor, int limit, CancellationToken ct)
    {
        lock (sync) return Task.FromResult(chats.Where(x => x.ParticipantIds.Contains(userId) && (cursor is null || ChatCursor.Compare(x.CreatedAt, x.Id, cursor) < 0)).OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id, StringComparer.Ordinal).Take(limit).ToList());
    }
    public Task<ChatMessage?> FindSendAsync(string chatId, string userId, string key, CancellationToken ct)
    { lock (sync) return Task.FromResult(Messages.SingleOrDefault(x => x.ConversationId == chatId && x.SenderId == userId && x.ClientMessageId == key)); }
    public async Task<(ChatMessage Message, bool Created)> InsertAsync(ChatMessage message, CancellationToken ct)
    {
        if (BeforeInsert is not null) await BeforeInsert(message);
        await Task.Yield();
        lock (sync)
        {
            var existing = Messages.SingleOrDefault(x => x.ConversationId == message.ConversationId && x.SenderId == message.SenderId && x.ClientMessageId == message.ClientMessageId);
            if (existing is not null) return (existing, false);
            Messages.Add(message);
            return (message, true);
        }
    }
    public Task<ChatMessage?> MessageAsync(string chatId, string messageId, CancellationToken ct)
    { lock (sync) return Task.FromResult(Messages.SingleOrDefault(x => x.ConversationId == chatId && x.Id == messageId)); }
    public Task<List<ChatMessage>> MessagesAsync(string chatId, ChatCursor? cursor, bool after, int limit, CancellationToken ct)
    {
        lock (sync)
        {
            var result = Messages.Where(x => x.ConversationId == chatId && (cursor is null || (after ? ChatCursor.Compare(x.CreatedAt, x.Id, cursor) > 0 : ChatCursor.Compare(x.CreatedAt, x.Id, cursor) < 0)));
            return Task.FromResult((after ? result.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id, StringComparer.Ordinal) : result.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id, StringComparer.Ordinal)).Take(limit).ToList());
        }
    }
    public Task<ChatReadMarker?> MarkerAsync(string chatId, string userId, CancellationToken ct)
    { lock (sync) return Task.FromResult(markers.GetValueOrDefault(chatId + ":" + userId)); }
    public async Task<ChatReadMarker> AdvanceAsync(string chatId, string userId, ChatMessage message, CancellationToken ct)
    {
        await Task.Yield();
        lock (sync)
        {
            var key = chatId + ":" + userId;
            var old = markers.GetValueOrDefault(key);
            if (old?.LastReadCreatedAt is DateTime time && ChatCursor.Compare(message.CreatedAt, message.Id, new(time, old.LastReadMessageId!)) <= 0) return old;
            var updated = new ChatReadMarker { Id = key, UserId = userId, ConversationId = chatId, LastReadCreatedAt = message.CreatedAt, LastReadMessageId = message.Id };
            markers[key] = updated;
            return updated;
        }
    }
    public Task<long> UnreadAsync(string chatId, string userId, ChatReadMarker? marker, CancellationToken ct)
    {
        lock (sync) return Task.FromResult(Messages.LongCount(x => x.ConversationId == chatId && x.SenderId != userId && (marker?.LastReadCreatedAt is not DateTime time || ChatCursor.Compare(x.CreatedAt, x.Id, new(time, marker.LastReadMessageId!)) > 0)));
    }
    public async Task<long> TotalUnreadAsync(string userId, CancellationToken ct)
    {
        List<ChatConversation> mine;
        lock (sync) mine = chats.Where(x => x.ParticipantIds.Contains(userId)).ToList();
        long total = 0;
        foreach (var chat in mine) total += await UnreadAsync(chat.Id, userId, await MarkerAsync(chat.Id, userId, ct), ct);
        return total;
    }
}
