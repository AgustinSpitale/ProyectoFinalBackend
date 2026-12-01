using MongoDB.Bson;
using ProyectAPI.DTOs;
using ProyectAPI.Models;
using ProyectAPI.Repositories;
namespace ProyectAPI.Services;

public interface IChatPublisher
{
    Task MessageAsync(string[] users, ChatMessageDto message, CancellationToken ct);
    Task ReadAsync(string userId, ChatReadState state, CancellationToken ct);
}

public sealed class ChatService(IChatRepository repository, IUserRepository users, ChatSendCoordinator sends, IChatPublisher publisher, TimeProvider clock)
{
    public static string Identity(string? id)
    {
        if (!ObjectId.TryParse(id, out var parsed)) throw new ChatOperationException("unauthorized", "Sesión inválida o expirada.", 401);
        return parsed.ToString();
    }
    private static string Id(string? id)
    {
        if (!ObjectId.TryParse(id, out var parsed)) throw new ChatOperationException("invalid_id", "Identificador inválido.");
        return parsed.ToString();
    }
    private static int Size(int pageSize)
    {
        if (pageSize is < 1 or > 100) throw new ChatOperationException("invalid_page_size", "El tamaño de página debe estar entre 1 y 100.");
        return pageSize;
    }
    private static ChatMessageDto Dto(ChatMessage message) => new(message.Id, message.ConversationId, message.SenderId, message.ClientMessageId, message.Text, message.CreatedAt);
    private async Task<ChatConversation> OwnedAsync(string userId, string? conversationId, CancellationToken ct)
    {
        var chat = await repository.GetAsync(Id(conversationId), ct);
        if (chat is null || !chat.ParticipantIds.Contains(userId, StringComparer.Ordinal))
            throw new ChatOperationException("chat_not_found", "Conversación no encontrada.", 404);
        return chat;
    }
    private async Task<ChatConversationDto> SummaryAsync(ChatConversation chat, string userId, CancellationToken ct)
    {
        var peerId = chat.ParticipantIds.Single(x => x != userId);
        var peer = await users.GetByIdAsync(peerId, ct);
        var marker = await repository.MarkerAsync(chat.Id, userId, ct);
        var last = (await repository.MessagesAsync(chat.Id, null, false, 1, ct)).FirstOrDefault();
        return new(chat.Id, new(peerId, peer?.Username ?? "Usuario", peer?.AvatarUrl ?? ""), chat.CreatedAt,
            last is null ? null : Dto(last), await repository.UnreadAsync(chat.Id, userId, marker, ct), marker?.LastReadMessageId, marker?.LastReadCreatedAt);
    }
    public async Task<ChatConversationDto> OpenAsync(string userId, string? recipientId, CancellationToken ct)
    {
        userId = Identity(userId);
        var recipient = Id(recipientId);
        if (recipient == userId) throw new ChatOperationException("invalid_recipient", "No puedes iniciar una conversación contigo mismo.");
        if (await users.GetByIdAsync(recipient, ct) is null) throw new ChatOperationException("user_not_found", "Usuario no encontrado.", 404);
        var pair = new[] { userId, recipient }.Order(StringComparer.Ordinal).ToArray();
        var chat = await repository.OpenAsync(new() { ParticipantKey = string.Join(':', pair), ParticipantIds = pair, CreatedAt = Now() }, ct);
        return await SummaryAsync(chat, userId, ct);
    }
    private DateTime Now() => DateTimeOffset.FromUnixTimeMilliseconds(clock.GetUtcNow().ToUnixTimeMilliseconds()).UtcDateTime;
    public async Task<ChatConversationPage> ListAsync(string userId, int pageSize, string? cursor, CancellationToken ct)
    {
        userId = Identity(userId);
        var size = Size(pageSize);
        var chats = await repository.ListAsync(userId, ChatCursor.Parse(cursor), size + 1, ct);
        var selected = chats.Take(size).ToList();
        var items = new List<ChatConversationDto>();
        foreach (var chat in selected) items.Add(await SummaryAsync(chat, userId, ct));
        var last = selected.LastOrDefault();
        return new(items, chats.Count > size && last is not null ? new ChatCursor(last.CreatedAt, last.Id).Encode() : null,
            await repository.TotalUnreadAsync(userId, ct));
    }
    public async Task<ChatMessagePage> MessagesAsync(string userId, string conversationId, int pageSize, string? before, string? after, CancellationToken ct)
    {
        userId = Identity(userId);
        var chat = await OwnedAsync(userId, conversationId, ct);
        var size = Size(pageSize);
        if (before is not null && after is not null) throw new ChatOperationException("invalid_cursor", "No puedes combinar cursores anteriores y posteriores.");
        var cursor = ChatCursor.Parse(before ?? after);
        var found = await repository.MessagesAsync(chat.Id, cursor, after is not null, size + 1, ct);
        var selected = found.Take(size).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();
        return new(selected.Select(Dto).ToList(), found.Count > size,
            selected.Count == 0 ? null : new ChatCursor(selected[0].CreatedAt, selected[0].Id).Encode(),
            selected.Count == 0 ? null : new ChatCursor(selected[^1].CreatedAt, selected[^1].Id).Encode());
    }
    public async Task<ChatMessageDto> SendAsync(string userId, ChatSendRequest request, CancellationToken ct)
    {
        userId = Identity(userId);
        var chat = await OwnedAsync(userId, request.ConversationId, ct);
        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > 2000) throw new ChatOperationException("invalid_text", "El mensaje debe contener texto y no superar 2000 caracteres.");
        if (!Guid.TryParse(request.ClientMessageId, out var key)) throw new ChatOperationException("invalid_client_message_id", "La clave del mensaje debe ser un GUID.");
        var clientId = key.ToString("D");
        var gate = sends.Gate(userId);
        await gate.WaitAsync(ct);
        try
        {
            var existing = await repository.FindSendAsync(chat.Id, userId, clientId, ct);
            if (existing is not null) return Existing(existing, request.Text);
            sends.Consume(userId);
            ChatMessage saved;
            bool created;
            // Always acquire user then conversation, using separate lock sets. This keeps the
            // quota atomic across conversations without a cycle between participants' locks.
            var conversationGate = sends.ConversationGate(chat.Id);
            await conversationGate.WaitAsync(ct);
            try
            {
                var latest = (await repository.MessagesAsync(chat.Id, null, false, 1, ct)).FirstOrDefault();
                var pending = new ChatMessage
                {
                    ConversationId = chat.Id, SenderId = userId, ClientMessageId = clientId, Text = request.Text, CreatedAt = Now()
                };
                if (latest is not null)
                {
                    // Commit order must also be cursor order, even after a clock rollback or
                    // a process restart whose ObjectId sorts below an existing same-ms ID.
                    if (pending.CreatedAt < latest.CreatedAt) pending.CreatedAt = latest.CreatedAt;
                    if (pending.CreatedAt == latest.CreatedAt && StringComparer.Ordinal.Compare(pending.Id, latest.Id) <= 0)
                        pending.CreatedAt = latest.CreatedAt.AddMilliseconds(1);
                }
                (saved, created) = await repository.InsertAsync(pending, ct);
            }
            finally { conversationGate.Release(); }
            var dto = Existing(saved, request.Text);
            if (created)
            {
                // Persistence is authoritative. Reconciliation recovers a failed live delivery.
                try { await publisher.MessageAsync(chat.ParticipantIds, dto, ct); }
                catch (Exception) { }
            }
            return dto;
        }
        finally { gate.Release(); }
    }
    private static ChatMessageDto Existing(ChatMessage message, string text)
    {
        if (!StringComparer.Ordinal.Equals(message.Text, text)) throw new ChatOperationException("idempotency_conflict", "Esta clave ya fue utilizada con otro contenido.", 409);
        return Dto(message);
    }
    public async Task<ChatReadState> ReadAsync(string userId, string conversationId, string? messageId, CancellationToken ct)
    {
        userId = Identity(userId);
        var chat = await OwnedAsync(userId, conversationId, ct);
        var message = await repository.MessageAsync(chat.Id, Id(messageId), ct)
            ?? throw new ChatOperationException("message_not_found", "Mensaje no encontrado.", 404);
        var marker = await repository.AdvanceAsync(chat.Id, userId, message, ct);
        var state = new ChatReadState(chat.Id, marker.LastReadMessageId, marker.LastReadCreatedAt, await repository.UnreadAsync(chat.Id, userId, marker, ct));
        try { await publisher.ReadAsync(userId, state, ct); } catch (Exception) { }
        return state;
    }
}
