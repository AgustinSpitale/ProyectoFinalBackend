using MongoDB.Bson;
using MongoDB.Driver;
using ProyectAPI.Infrastructure;
using ProyectAPI.Models;
using ProyectAPI.Services;
namespace ProyectAPI.Repositories;

public interface IChatRepository
{
    Task<ChatConversation> OpenAsync(ChatConversation conversation, CancellationToken ct);
    Task<ChatConversation?> GetAsync(string id, CancellationToken ct);
    Task<List<ChatConversation>> ListAsync(string userId, ChatCursor? cursor, int limit, CancellationToken ct);
    Task<ChatMessage?> FindSendAsync(string conversationId, string senderId, string key, CancellationToken ct);
    Task<(ChatMessage Message, bool Created)> InsertAsync(ChatMessage message, CancellationToken ct);
    Task<ChatMessage?> MessageAsync(string conversationId, string messageId, CancellationToken ct);
    Task<List<ChatMessage>> MessagesAsync(string conversationId, ChatCursor? cursor, bool after, int limit, CancellationToken ct);
    Task<ChatReadMarker?> MarkerAsync(string conversationId, string userId, CancellationToken ct);
    Task<ChatReadMarker> AdvanceAsync(string conversationId, string userId, ChatMessage message, CancellationToken ct);
    Task<long> UnreadAsync(string conversationId, string userId, ChatReadMarker? marker, CancellationToken ct);
    Task<long> TotalUnreadAsync(string userId, CancellationToken ct);
}

public sealed class ChatRepository : IChatRepository
{
    private readonly IMongoCollection<ChatConversation> conversations;
    private readonly IMongoCollection<ChatMessage> messages;
    private readonly IMongoCollection<ChatReadMarker> markers;
    private readonly Lazy<Task> indexes;
    public ChatRepository(MongoDbContext context)
    {
        conversations = context.Database.GetCollection<ChatConversation>("ChatConversations");
        messages = context.Database.GetCollection<ChatMessage>("ChatMessages");
        markers = context.Database.GetCollection<ChatReadMarker>("ChatReadMarkers");
        indexes = new(CreateIndexesAsync);
    }
    private async Task CreateIndexesAsync()
    {
        await conversations.Indexes.CreateManyAsync([
            new(Builders<ChatConversation>.IndexKeys.Ascending(x => x.ParticipantKey), new() { Unique = true }),
            new(Builders<ChatConversation>.IndexKeys.Ascending(x => x.ParticipantIds).Descending(x => x.CreatedAt).Descending(x => x.Id))]);
        await messages.Indexes.CreateManyAsync([
            new(Builders<ChatMessage>.IndexKeys.Ascending(x => x.ConversationId).Ascending(x => x.SenderId).Ascending(x => x.ClientMessageId), new() { Unique = true }),
            new(Builders<ChatMessage>.IndexKeys.Ascending(x => x.ConversationId).Ascending(x => x.CreatedAt).Ascending(x => x.Id))]);
    }
    private Task Ready(CancellationToken ct) => indexes.Value.WaitAsync(ct);
    public async Task<ChatConversation> OpenAsync(ChatConversation conversation, CancellationToken ct)
    {
        await Ready(ct);
        try { await conversations.InsertOneAsync(conversation, cancellationToken: ct); return conversation; }
        catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
        { return await conversations.Find(x => x.ParticipantKey == conversation.ParticipantKey).FirstAsync(ct); }
    }
    public async Task<ChatConversation?> GetAsync(string id, CancellationToken ct)
    { await Ready(ct); return await conversations.Find(x => x.Id == id).FirstOrDefaultAsync(ct); }
    public async Task<List<ChatConversation>> ListAsync(string userId, ChatCursor? cursor, int limit, CancellationToken ct)
    {
        await Ready(ct);
        var f = Builders<ChatConversation>.Filter;
        var filter = f.AnyEq(x => x.ParticipantIds, userId);
        if (cursor is not null) filter &= f.Lt(x => x.CreatedAt, cursor.CreatedAt) | (f.Eq(x => x.CreatedAt, cursor.CreatedAt) & f.Lt(x => x.Id, cursor.Id));
        return await conversations.Find(filter).SortByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Limit(limit).ToListAsync(ct);
    }
    public async Task<ChatMessage?> FindSendAsync(string conversationId, string senderId, string key, CancellationToken ct)
    { await Ready(ct); return await messages.Find(x => x.ConversationId == conversationId && x.SenderId == senderId && x.ClientMessageId == key).FirstOrDefaultAsync(ct); }
    public async Task<(ChatMessage Message, bool Created)> InsertAsync(ChatMessage message, CancellationToken ct)
    {
        await Ready(ct);
        try { await messages.InsertOneAsync(message, cancellationToken: ct); return (message, true); }
        catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
        { return ((await FindSendAsync(message.ConversationId, message.SenderId, message.ClientMessageId, ct))!, false); }
    }
    public async Task<ChatMessage?> MessageAsync(string conversationId, string messageId, CancellationToken ct)
    { await Ready(ct); return await messages.Find(x => x.ConversationId == conversationId && x.Id == messageId).FirstOrDefaultAsync(ct); }
    public async Task<List<ChatMessage>> MessagesAsync(string conversationId, ChatCursor? cursor, bool after, int limit, CancellationToken ct)
    {
        await Ready(ct);
        var f = Builders<ChatMessage>.Filter;
        var filter = f.Eq(x => x.ConversationId, conversationId);
        if (cursor is not null) filter &= after
            ? f.Gt(x => x.CreatedAt, cursor.CreatedAt) | (f.Eq(x => x.CreatedAt, cursor.CreatedAt) & f.Gt(x => x.Id, cursor.Id))
            : f.Lt(x => x.CreatedAt, cursor.CreatedAt) | (f.Eq(x => x.CreatedAt, cursor.CreatedAt) & f.Lt(x => x.Id, cursor.Id));
        var sort = after ? Builders<ChatMessage>.Sort.Ascending(x => x.CreatedAt).Ascending(x => x.Id) : Builders<ChatMessage>.Sort.Descending(x => x.CreatedAt).Descending(x => x.Id);
        return await messages.Find(filter).Sort(sort).Limit(limit).ToListAsync(ct);
    }
    public async Task<ChatReadMarker?> MarkerAsync(string conversationId, string userId, CancellationToken ct)
    { await Ready(ct); return await markers.Find(x => x.Id == conversationId + ":" + userId).FirstOrDefaultAsync(ct); }
    public async Task<ChatReadMarker> AdvanceAsync(string conversationId, string userId, ChatMessage message, CancellationToken ct)
    {
        await Ready(ct);
        var id = conversationId + ":" + userId;
        var f = Builders<ChatReadMarker>.Filter;
        try
        {
            await markers.UpdateOneAsync(f.Eq(x => x.Id, id), Builders<ChatReadMarker>.Update
                .SetOnInsert(x => x.ConversationId, conversationId).SetOnInsert(x => x.UserId, userId), new() { IsUpsert = true }, ct);
        }
        catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey) { }
        var advancing = f.Eq(x => x.Id, id) & (f.Eq(x => x.LastReadCreatedAt, null)
            | f.Lt(x => x.LastReadCreatedAt, message.CreatedAt)
            | (f.Eq(x => x.LastReadCreatedAt, message.CreatedAt) & f.Lt(x => x.LastReadMessageId, message.Id)));
        await markers.UpdateOneAsync(advancing, Builders<ChatReadMarker>.Update.Set(x => x.LastReadCreatedAt, message.CreatedAt).Set(x => x.LastReadMessageId, message.Id), cancellationToken: ct);
        return (await MarkerAsync(conversationId, userId, ct))!;
    }
    public async Task<long> UnreadAsync(string conversationId, string userId, ChatReadMarker? marker, CancellationToken ct)
    {
        await Ready(ct);
        var f = Builders<ChatMessage>.Filter;
        var filter = f.Eq(x => x.ConversationId, conversationId) & f.Ne(x => x.SenderId, userId);
        if (marker?.LastReadCreatedAt is DateTime time) filter &= f.Gt(x => x.CreatedAt, time) | (f.Eq(x => x.CreatedAt, time) & f.Gt(x => x.Id, marker.LastReadMessageId));
        return await messages.CountDocumentsAsync(filter, cancellationToken: ct);
    }
    public async Task<long> TotalUnreadAsync(string userId, CancellationToken ct)
    {
        await Ready(ct);
        long total = 0;
        using var cursor = await conversations.Find(x => x.ParticipantIds.Contains(userId)).ToCursorAsync(ct);
        while (await cursor.MoveNextAsync(ct))
            foreach (var chat in cursor.Current) total += await UnreadAsync(chat.Id, userId, await MarkerAsync(chat.Id, userId, ct), ct);
        return total;
    }
}
