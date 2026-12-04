using Microsoft.AspNetCore.SignalR;
using MongoDB.Bson;
using MongoDB.Driver;
using ProyectAPI.DTOs;
using ProyectAPI.Hubs;
using ProyectAPI.Infrastructure;
using ProyectAPI.Models;

namespace ProyectAPI.Services;

public sealed class DirectChatService
{
    private readonly IMongoCollection<User> _users;
    private readonly IMongoCollection<ChatConversation> _conversations;
    private readonly IMongoCollection<ChatMessage> _messages;
    private readonly IMongoCollection<AppNotification> _notifications;
    private readonly SocialService _socialService;
    private readonly IHubContext<ChatHub> _hubContext;
    private readonly Lazy<Task> _indexesInitialization;

    public DirectChatService(
        MongoDbContext context,
        SocialService socialService,
        IHubContext<ChatHub> hubContext)
    {
        _users = context.Database.GetCollection<User>("users");
        _conversations = context.Database.GetCollection<ChatConversation>("conversations");
        _messages = context.Database.GetCollection<ChatMessage>("chat_messages");
        _notifications = context.Database.GetCollection<AppNotification>("notifications");
        _socialService = socialService;
        _hubContext = hubContext;
        _indexesInitialization = new Lazy<Task>(CreateIndexesAsync);
    }

    private async Task CreateIndexesAsync()
    {
        await _conversations.Indexes.CreateManyAsync(
        [
            new CreateIndexModel<ChatConversation>(
                Builders<ChatConversation>.IndexKeys.Ascending(c => c.ParticipantKey),
                new CreateIndexOptions { Name = "conversations_participant_key_unique", Unique = true, Sparse = true }
            ),
            new CreateIndexModel<ChatConversation>(
                Builders<ChatConversation>.IndexKeys.Ascending(c => c.ParticipantIds),
                new CreateIndexOptions { Name = "conversations_participants" }
            ),
            new CreateIndexModel<ChatConversation>(
                Builders<ChatConversation>.IndexKeys.Descending(c => c.UpdatedAt),
                new CreateIndexOptions { Name = "conversations_updated" }
            )
        ]);

        await _messages.Indexes.CreateManyAsync(
        [
            new CreateIndexModel<ChatMessage>(
                Builders<ChatMessage>.IndexKeys
                    .Ascending(m => m.ConversationId)
                    .Ascending(m => m.CreatedAt)
                    .Ascending(m => m.Id),
                new CreateIndexOptions { Name = "chat_messages_conv_created" }
            ),
            new CreateIndexModel<ChatMessage>(
                Builders<ChatMessage>.IndexKeys
                    .Ascending(m => m.ConversationId)
                    .Ascending(m => m.SenderId)
                    .Ascending(m => m.ClientMessageId),
                new CreateIndexOptions { Name = "chat_messages_idempotency_unique", Unique = true }
            )
        ]);
    }

    private Task EnsureIndexesAsync(CancellationToken ct) =>
        _indexesInitialization.Value.WaitAsync(ct);

    public async Task<ConversationDto> GetOrCreateDirectConversationAsync(
        string currentUserId,
        string recipientId,
        CancellationToken ct)
    {
        if (!ObjectId.TryParse(currentUserId, out _) || !ObjectId.TryParse(recipientId, out _))
            throw new InvalidOperationException("Identificador de usuario inválido.");

        if (currentUserId == recipientId)
            throw new InvalidOperationException("No podés enviarte mensajes a vos mismo.");

        await EnsureIndexesAsync(ct);

        var currentUser = await _users.Find(u => u.Id == currentUserId && u.IsActive).FirstOrDefaultAsync(ct);
        var recipient = await _users.Find(u => u.Id == recipientId && u.IsActive).FirstOrDefaultAsync(ct);
        if (currentUser == null || recipient == null)
            throw new KeyNotFoundException("Usuario no encontrado.");

        var senderFollowsReceiver = await _socialService.IsFollowingAsync(currentUserId, recipientId, ct);
        var receiverFollowsSender = await _socialService.IsFollowingAsync(recipientId, currentUserId, ct);

        var participants = SocialService.SortParticipants(currentUserId, recipientId);
        var participantKey = SocialService.BuildParticipantKey(currentUserId, recipientId);
        var existing = await _conversations.Find(c => c.ParticipantKey == participantKey || c.ParticipantIds == participants).FirstOrDefaultAsync(ct);

        if (existing != null)
        {
            if (senderFollowsReceiver && receiverFollowsSender && existing.Status != ChatConversationStatus.Direct)
            {
                existing.Status = ChatConversationStatus.Direct;
                existing.RejectedBy = null;
                existing.UpdatedAt = DateTime.UtcNow;
                await _conversations.UpdateOneAsync(
                    c => c.Id == existing.Id,
                    Builders<ChatConversation>.Update
                        .Set(c => c.Status, ChatConversationStatus.Direct)
                        .Set(c => c.RejectedBy, null)
                        .Set(c => c.UpdatedAt, existing.UpdatedAt),
                    cancellationToken: ct
                );
            }
            else if (existing.Status == ChatConversationStatus.Rejected && senderFollowsReceiver)
            {
                // Si antes fue rechazado pero quien envía sigue intentando y la otra parte no lo sigue, sigue rechazado
                // (a menos que la otra persona acepte o lo siga). Igual permitimos abrir si ya estaba aceptado o mutuo.
            }

            if (!senderFollowsReceiver && !(existing.Status == ChatConversationStatus.Direct && existing.AcceptedBy == currentUserId))
            {
                throw new InvalidOperationException("Debés seguir a este usuario para poder enviarle mensajes.");
            }

            return await BuildConversationDtoAsync(existing, currentUserId, recipient, senderFollowsReceiver, receiverFollowsSender, ct);
        }

        if (!senderFollowsReceiver)
        {
            throw new InvalidOperationException("Debés seguir a este usuario para poder enviarle mensajes.");
        }

        var status = receiverFollowsSender ? ChatConversationStatus.Direct : ChatConversationStatus.Pending;
        var now = DateTime.UtcNow;
        var conv = new ChatConversation
        {
            ParticipantKey = participantKey,
            ParticipantIds = participants,
            Status = status,
            InitiatorId = currentUserId,
            CreatedAt = now,
            UpdatedAt = now
        };

        try
        {
            await _conversations.InsertOneAsync(conv, cancellationToken: ct);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            conv = await _conversations.Find(c => c.ParticipantKey == participantKey).FirstAsync(ct);
        }
        return await BuildConversationDtoAsync(conv, currentUserId, recipient, senderFollowsReceiver, receiverFollowsSender, ct);
    }

    public async Task<ConversationsPageDto> GetConversationsAsync(
        string userId,
        string? cursor,
        int pageSize,
        CancellationToken ct)
    {
        await EnsureIndexesAsync(ct);
        var size = Math.Clamp(pageSize, 1, 50);

        var allMine = await _conversations
            .Find(c => c.ParticipantIds.Contains(userId))
            .SortByDescending(c => c.UpdatedAt)
            .ThenByDescending(c => c.Id)
            .ToListAsync(ct);

        var pendingRequestsCount = allMine.Count(c =>
            c.Status == ChatConversationStatus.Pending
            && c.InitiatorId != userId
            && c.LastMessage != null);

        // En la bandeja principal se ven:
        // - Conversaciones directas (mutuas o aceptadas)
        // - Solicitudes enviadas por el propio usuario (para que vea el estado "Solicitud enviada")
        var visible = allMine.Where(c =>
            c.Status == ChatConversationStatus.Direct
            || (c.Status == ChatConversationStatus.Pending && c.InitiatorId == userId)
            || (c.Status == ChatConversationStatus.Rejected && c.InitiatorId == userId && c.LastMessage != null)
        ).ToList();

        var totalUnread = 0;
        var dtos = new List<ConversationDto>(visible.Count);

        var otherIds = visible
            .Select(c => c.ParticipantIds.FirstOrDefault(p => p != userId) ?? string.Empty)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct()
            .ToList();

        var users = otherIds.Count > 0
            ? await _users.Find(u => otherIds.Contains(u.Id)).ToListAsync(ct)
            : new List<User>();
        var userMap = users.ToDictionary(u => u.Id);

        foreach (var conv in visible)
        {
            var otherId = conv.ParticipantIds.FirstOrDefault(p => p != userId) ?? string.Empty;
            if (!userMap.TryGetValue(otherId, out var otherUser)) continue;

            var senderFollows = await _socialService.IsFollowingAsync(userId, otherId, ct);
            var otherFollows = await _socialService.IsFollowingAsync(otherId, userId, ct);

            // Auto-promover si ahora hay seguimiento mutuo
            if (senderFollows && otherFollows && conv.Status != ChatConversationStatus.Direct)
            {
                conv.Status = ChatConversationStatus.Direct;
                await _conversations.UpdateOneAsync(
                    c => c.Id == conv.Id,
                    Builders<ChatConversation>.Update.Set(c => c.Status, ChatConversationStatus.Direct),
                    cancellationToken: ct
                );
            }

            var dto = await BuildConversationDtoAsync(conv, userId, otherUser, senderFollows, otherFollows, ct);
            if (conv.Status == ChatConversationStatus.Direct)
            {
                totalUnread += dto.UnreadCount;
            }
            dtos.Add(dto);
        }

        // Paginación por cursor (ID)
        var startIndex = 0;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            var idx = dtos.FindIndex(c => c.Id == cursor);
            if (idx >= 0) startIndex = idx + 1;
        }

        var pageItems = dtos.Skip(startIndex).Take(size).ToList();
        var nextCursor = startIndex + pageItems.Count < dtos.Count ? pageItems[^1].Id : null;

        return new ConversationsPageDto(pageItems, totalUnread, pendingRequestsCount, nextCursor);
    }

    public async Task<List<ConversationDto>> GetMessageRequestsAsync(string userId, CancellationToken ct)
    {
        await EnsureIndexesAsync(ct);

        var pending = await _conversations
            .Find(c =>
                c.ParticipantIds.Contains(userId)
                && c.Status == ChatConversationStatus.Pending
                && c.InitiatorId != userId)
            .SortByDescending(c => c.UpdatedAt)
            .ToListAsync(ct);

        // Solo mostrar solicitudes que tengan al menos un mensaje enviado
        pending = pending.Where(c => c.LastMessage != null).ToList();
        if (pending.Count == 0) return new List<ConversationDto>();

        var otherIds = pending
            .Select(c => c.ParticipantIds.FirstOrDefault(p => p != userId) ?? string.Empty)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct()
            .ToList();

        var users = await _users.Find(u => otherIds.Contains(u.Id)).ToListAsync(ct);
        var userMap = users.ToDictionary(u => u.Id);

        var results = new List<ConversationDto>(pending.Count);
        foreach (var conv in pending)
        {
            var otherId = conv.ParticipantIds.FirstOrDefault(p => p != userId) ?? string.Empty;
            if (!userMap.TryGetValue(otherId, out var otherUser)) continue;

            var senderFollows = await _socialService.IsFollowingAsync(userId, otherId, ct);
            var otherFollows = await _socialService.IsFollowingAsync(otherId, userId, ct);

            // Si entretanto ya se siguen mutuamente, la promovemos y no queda como solicitud
            if (senderFollows && otherFollows)
            {
                await _conversations.UpdateOneAsync(
                    c => c.Id == conv.Id,
                    Builders<ChatConversation>.Update.Set(c => c.Status, ChatConversationStatus.Direct),
                    cancellationToken: ct
                );
                continue;
            }

            results.Add(await BuildConversationDtoAsync(conv, userId, otherUser, senderFollows, otherFollows, ct));
        }

        return results;
    }

    public async Task<ConversationDto> RespondToRequestAsync(
        string userId,
        string conversationId,
        bool accept,
        CancellationToken ct)
    {
        if (!ObjectId.TryParse(conversationId, out _))
            throw new KeyNotFoundException("Conversación no encontrada.");

        await EnsureIndexesAsync(ct);

        var conv = await _conversations.Find(c => c.Id == conversationId).FirstOrDefaultAsync(ct);
        if (conv == null || !conv.ParticipantIds.Contains(userId))
            throw new KeyNotFoundException("Conversación no encontrada.");

        if (conv.Status != ChatConversationStatus.Pending || conv.InitiatorId == userId)
            throw new InvalidOperationException("Esta conversación no es una solicitud pendiente para vos.");

        var otherId = conv.ParticipantIds.First(p => p != userId);
        var actor = await _users.Find(u => u.Id == userId).FirstOrDefaultAsync(ct);
        var otherUser = await _users.Find(u => u.Id == otherId).FirstOrDefaultAsync(ct);
        if (actor == null || otherUser == null)
            throw new KeyNotFoundException("Usuario no encontrado.");

        if (accept)
        {
            conv.Status = ChatConversationStatus.Direct;
            conv.AcceptedBy = userId;
            conv.RejectedBy = null;
            conv.UpdatedAt = DateTime.UtcNow;

            await _conversations.UpdateOneAsync(
                c => c.Id == conv.Id,
                Builders<ChatConversation>.Update
                    .Set(c => c.Status, ChatConversationStatus.Direct)
                    .Set(c => c.AcceptedBy, userId)
                    .Set(c => c.RejectedBy, null)
                    .Set(c => c.UpdatedAt, conv.UpdatedAt),
                cancellationToken: ct
            );

            var notification = new AppNotification
            {
                RecipientId = otherId,
                ActorId = userId,
                ActorUsername = actor.Username,
                ActorAvatarUrl = actor.AvatarUrl,
                Type = "message_request_accepted",
                Message = $"{actor.Username} aceptó tu solicitud de mensaje",
                ReferenceId = conv.Id,
                Read = false,
                CreatedAt = DateTime.UtcNow
            };
            await _notifications.InsertOneAsync(notification, cancellationToken: ct);
            await _hubContext.Clients.Group(ChatHub.UserGroup(otherId))
                .SendAsync("NotificationReceived", new NotificationDto(
                    notification.Id,
                    notification.Type,
                    notification.ActorId,
                    notification.ActorUsername,
                    notification.ActorAvatarUrl,
                    notification.Message,
                    notification.ReferenceId,
                    notification.Read,
                    notification.CreatedAt
                ), ct);
        }
        else
        {
            conv.Status = ChatConversationStatus.Rejected;
            conv.RejectedBy = userId;
            conv.UpdatedAt = DateTime.UtcNow;

            await _conversations.UpdateOneAsync(
                c => c.Id == conv.Id,
                Builders<ChatConversation>.Update
                    .Set(c => c.Status, ChatConversationStatus.Rejected)
                    .Set(c => c.RejectedBy, userId)
                    .Set(c => c.UpdatedAt, conv.UpdatedAt),
                cancellationToken: ct
            );
        }

        await _hubContext.Clients.Group(ChatHub.UserGroup(userId))
            .SendAsync("ConversationUpdated", new { conversationId = conv.Id }, ct);
        await _hubContext.Clients.Group(ChatHub.UserGroup(otherId))
            .SendAsync("ConversationUpdated", new { conversationId = conv.Id }, ct);

        var senderFollows = await _socialService.IsFollowingAsync(userId, otherId, ct);
        var otherFollows = await _socialService.IsFollowingAsync(otherId, userId, ct);
        return await BuildConversationDtoAsync(conv, userId, otherUser, senderFollows, otherFollows, ct);
    }

    public async Task<MessagesPageDto> GetMessagesAsync(
        string userId,
        string conversationId,
        string? before,
        string? after,
        int pageSize,
        CancellationToken ct)
    {
        if (!ObjectId.TryParse(conversationId, out _))
            throw new KeyNotFoundException("Conversación no encontrada.");

        await EnsureIndexesAsync(ct);

        var conv = await _conversations.Find(c => c.Id == conversationId).FirstOrDefaultAsync(ct);
        if (conv == null || !conv.ParticipantIds.Contains(userId))
            throw new KeyNotFoundException("Conversación no encontrada.");

        var size = Math.Clamp(pageSize, 1, 50);

        if (!string.IsNullOrWhiteSpace(after))
        {
            var anchor = ObjectId.TryParse(after, out _)
                ? await _messages.Find(m => m.Id == after && m.ConversationId == conversationId).FirstOrDefaultAsync(ct)
                : null;

            var filter = Builders<ChatMessage>.Filter.Eq(m => m.ConversationId, conversationId);
            if (anchor != null)
            {
                filter = Builders<ChatMessage>.Filter.And(
                    filter,
                    Builders<ChatMessage>.Filter.Or(
                        Builders<ChatMessage>.Filter.Gt(m => m.CreatedAt, anchor.CreatedAt),
                        Builders<ChatMessage>.Filter.And(
                            Builders<ChatMessage>.Filter.Eq(m => m.CreatedAt, anchor.CreatedAt),
                            Builders<ChatMessage>.Filter.Gt(m => m.Id, anchor.Id)
                        )
                    )
                );
            }

            var asc = await _messages.Find(filter)
                .SortBy(m => m.CreatedAt)
                .ThenBy(m => m.Id)
                .Limit(size + 1)
                .ToListAsync(ct);

            var hasMore = asc.Count > size;
            var items = asc.Take(size).Select(MapMessage).ToList();
            return new MessagesPageDto(
                items,
                hasMore,
                items.Count > 0 ? items[0].Id : null,
                items.Count > 0 ? items[^1].Id : null
            );
        }

        var beforeFilter = Builders<ChatMessage>.Filter.Eq(m => m.ConversationId, conversationId);
        if (!string.IsNullOrWhiteSpace(before) && ObjectId.TryParse(before, out _))
        {
            var anchor = await _messages.Find(m => m.Id == before && m.ConversationId == conversationId).FirstOrDefaultAsync(ct);
            if (anchor != null)
            {
                beforeFilter = Builders<ChatMessage>.Filter.And(
                    beforeFilter,
                    Builders<ChatMessage>.Filter.Or(
                        Builders<ChatMessage>.Filter.Lt(m => m.CreatedAt, anchor.CreatedAt),
                        Builders<ChatMessage>.Filter.And(
                            Builders<ChatMessage>.Filter.Eq(m => m.CreatedAt, anchor.CreatedAt),
                            Builders<ChatMessage>.Filter.Lt(m => m.Id, anchor.Id)
                        )
                    )
                );
            }
        }

        var desc = await _messages.Find(beforeFilter)
            .SortByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Limit(size + 1)
            .ToListAsync(ct);

        var hasOlder = desc.Count > size;
        var page = desc.Take(size).Reverse().Select(MapMessage).ToList();
        return new MessagesPageDto(
            page,
            hasOlder,
            page.Count > 0 ? page[0].Id : null,
            page.Count > 0 ? page[^1].Id : null
        );
    }

    public async Task<SendMessageResult> SendMessageAsync(
        string senderId,
        string conversationId,
        string clientMessageId,
        string text,
        CancellationToken ct)
    {
        if (!ObjectId.TryParse(conversationId, out _))
            return new SendMessageResult(null, new ChatHubErrorDto("not_found", "Conversación no encontrada."));

        if (string.IsNullOrWhiteSpace(text))
            return new SendMessageResult(null, new ChatHubErrorDto("validation", "Escribí un mensaje."));

        if (text.Length > 2000)
            return new SendMessageResult(null, new ChatHubErrorDto("validation", "El mensaje puede tener hasta 2000 caracteres."));

        await EnsureIndexesAsync(ct);

        var conv = await _conversations.Find(c => c.Id == conversationId).FirstOrDefaultAsync(ct);
        if (conv == null || !conv.ParticipantIds.Contains(senderId))
            return new SendMessageResult(null, new ChatHubErrorDto("not_found", "Conversación no encontrada."));

        var otherId = conv.ParticipantIds.First(p => p != senderId);
        var sender = await _users.Find(u => u.Id == senderId && u.IsActive).FirstOrDefaultAsync(ct);
        var receiver = await _users.Find(u => u.Id == otherId && u.IsActive).FirstOrDefaultAsync(ct);

        if (sender == null || receiver == null)
            return new SendMessageResult(null, new ChatHubErrorDto("forbidden", "Usuario inactivo o no encontrado."));

        var senderFollows = await _socialService.IsFollowingAsync(senderId, otherId, ct);
        var receiverFollows = await _socialService.IsFollowingAsync(otherId, senderId, ct);

        // Si ambos se siguen mutuamente, siempre es chat directo normal
        if (senderFollows && receiverFollows && conv.Status != ChatConversationStatus.Direct)
        {
            conv.Status = ChatConversationStatus.Direct;
            conv.RejectedBy = null;
            await _conversations.UpdateOneAsync(
                c => c.Id == conv.Id,
                Builders<ChatConversation>.Update
                    .Set(c => c.Status, ChatConversationStatus.Direct)
                    .Set(c => c.RejectedBy, null),
                cancellationToken: ct
            );
        }
        else if (conv.Status == ChatConversationStatus.Rejected)
        {
            return new SendMessageResult(null, new ChatHubErrorDto("rejected", "Tu solicitud de mensaje fue rechazada por este usuario."));
        }
        else if (!senderFollows && !(conv.Status == ChatConversationStatus.Direct && conv.AcceptedBy == senderId))
        {
            return new SendMessageResult(null, new ChatHubErrorDto("follow_required", "Debés seguir a este usuario para poder enviarle mensajes."));
        }

        var safeClientMsgId = string.IsNullOrWhiteSpace(clientMessageId)
            ? Guid.NewGuid().ToString("N")
            : clientMessageId.Trim();

        // Idempotencia ante reintentos de SignalR
        var existingMsg = await _messages
            .Find(m => m.ConversationId == conversationId && m.SenderId == senderId && m.ClientMessageId == safeClientMsgId)
            .FirstOrDefaultAsync(ct);

        if (existingMsg != null)
        {
            return new SendMessageResult(MapMessage(existingMsg), null);
        }

        var isFirstMessageInPendingRequest = conv.Status == ChatConversationStatus.Pending && conv.LastMessage == null;

        var msg = new ChatMessage
        {
            ConversationId = conversationId,
            SenderId = senderId,
            SenderUsername = sender.Username,
            ClientMessageId = safeClientMsgId,
            Text = text,
            CreatedAt = DateTime.UtcNow
        };

        try
        {
            await _messages.InsertOneAsync(msg, cancellationToken: ct);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            var dup = await _messages
                .Find(m => m.ConversationId == conversationId && m.SenderId == senderId && m.ClientMessageId == safeClientMsgId)
                .FirstOrDefaultAsync(ct);
            if (dup != null) return new SendMessageResult(MapMessage(dup), null);
            throw;
        }

        var snapshot = new ChatMessageSnapshot
        {
            Id = msg.Id,
            SenderId = msg.SenderId,
            SenderUsername = msg.SenderUsername,
            ClientMessageId = msg.ClientMessageId,
            Text = msg.Text,
            CreatedAt = msg.CreatedAt
        };

        var senderRead = new ConversationReadState
        {
            LastReadMessageId = msg.Id,
            LastReadCreatedAt = msg.CreatedAt
        };

        await _conversations.UpdateOneAsync(
            c => c.Id == conv.Id,
            Builders<ChatConversation>.Update
                .Set(c => c.LastMessage, snapshot)
                .Set(c => c.UpdatedAt, msg.CreatedAt)
                .Set($"ReadStates.{senderId}", senderRead),
            cancellationToken: ct
        );

        var dto = MapMessage(msg);

        await _hubContext.Clients.Group(ChatHub.UserGroup(senderId))
            .SendAsync("MessageReceived", dto, ct);

        if (conv.Status == ChatConversationStatus.Pending && conv.InitiatorId == senderId)
        {
            // Al receptor le llega como solicitud de mensaje (no a su bandeja principal directa)
            await _hubContext.Clients.Group(ChatHub.UserGroup(otherId))
                .SendAsync("MessageRequestReceived", new
                {
                    conversationId = conv.Id,
                    senderId,
                    senderUsername = sender.Username,
                    message = dto
                }, ct);

            if (isFirstMessageInPendingRequest)
            {
                var notification = new AppNotification
                {
                    RecipientId = otherId,
                    ActorId = senderId,
                    ActorUsername = sender.Username,
                    ActorAvatarUrl = sender.AvatarUrl,
                    Type = "message_request",
                    Message = $"{sender.Username} te envió una solicitud de mensaje",
                    ReferenceId = conv.Id,
                    Read = false,
                    CreatedAt = msg.CreatedAt
                };
                await _notifications.InsertOneAsync(notification, cancellationToken: ct);
                await _hubContext.Clients.Group(ChatHub.UserGroup(otherId))
                    .SendAsync("NotificationReceived", new NotificationDto(
                        notification.Id,
                        notification.Type,
                        notification.ActorId,
                        notification.ActorUsername,
                        notification.ActorAvatarUrl,
                        notification.Message,
                        notification.ReferenceId,
                        notification.Read,
                        notification.CreatedAt
                    ), ct);
            }
        }
        else
        {
            await _hubContext.Clients.Group(ChatHub.UserGroup(otherId))
                .SendAsync("MessageReceived", dto, ct);
        }

        return new SendMessageResult(dto, null);
    }

    public async Task<ReadStateDto> MarkAsReadAsync(
        string userId,
        string conversationId,
        string messageId,
        CancellationToken ct)
    {
        if (!ObjectId.TryParse(conversationId, out _) || !ObjectId.TryParse(messageId, out _))
            throw new KeyNotFoundException("Conversación o mensaje no encontrado.");

        await EnsureIndexesAsync(ct);

        var conv = await _conversations.Find(c => c.Id == conversationId).FirstOrDefaultAsync(ct);
        if (conv == null || !conv.ParticipantIds.Contains(userId))
            throw new KeyNotFoundException("Conversación no encontrada.");

        var msg = await _messages.Find(m => m.Id == messageId && m.ConversationId == conversationId).FirstOrDefaultAsync(ct);
        if (msg == null)
            throw new KeyNotFoundException("Mensaje no encontrado.");

        var existing = conv.ReadStates.GetValueOrDefault(userId);
        var effectiveCreatedAt = msg.CreatedAt;
        var effectiveMessageId = msg.Id;

        if (existing != null && existing.LastReadCreatedAt > msg.CreatedAt)
        {
            effectiveCreatedAt = existing.LastReadCreatedAt;
            effectiveMessageId = existing.LastReadMessageId;
        }
        else
        {
            var newState = new ConversationReadState
            {
                LastReadMessageId = msg.Id,
                LastReadCreatedAt = msg.CreatedAt
            };
            await _conversations.UpdateOneAsync(
                c => c.Id == conv.Id,
                Builders<ChatConversation>.Update.Set($"ReadStates.{userId}", newState),
                cancellationToken: ct
            );
        }

        var unreadCount = await CountUnreadAsync(conv.Id, userId, effectiveCreatedAt, effectiveMessageId, ct);
        var readDto = new ReadStateDto(conv.Id, effectiveMessageId, effectiveCreatedAt, unreadCount);

        await _hubContext.Clients.Group(ChatHub.UserGroup(userId))
            .SendAsync("ReadStateUpdated", readDto, ct);

        return readDto;
    }

    private async Task<int> CountUnreadAsync(
        string conversationId,
        string userId,
        DateTime? lastReadCreatedAt,
        string? lastReadMessageId,
        CancellationToken ct)
    {
        var filter = Builders<ChatMessage>.Filter.And(
            Builders<ChatMessage>.Filter.Eq(m => m.ConversationId, conversationId),
            Builders<ChatMessage>.Filter.Ne(m => m.SenderId, userId)
        );

        if (lastReadCreatedAt.HasValue && !string.IsNullOrEmpty(lastReadMessageId))
        {
            filter = Builders<ChatMessage>.Filter.And(
                filter,
                Builders<ChatMessage>.Filter.Or(
                    Builders<ChatMessage>.Filter.Gt(m => m.CreatedAt, lastReadCreatedAt.Value),
                    Builders<ChatMessage>.Filter.And(
                        Builders<ChatMessage>.Filter.Eq(m => m.CreatedAt, lastReadCreatedAt.Value),
                        Builders<ChatMessage>.Filter.Gt(m => m.Id, lastReadMessageId)
                    )
                )
            );
        }

        return (int)await _messages.CountDocumentsAsync(filter, cancellationToken: ct);
    }

    private async Task<ConversationDto> BuildConversationDtoAsync(
        ChatConversation conv,
        string viewerId,
        User otherUser,
        bool senderFollowsReceiver,
        bool receiverFollowsSender,
        CancellationToken ct)
    {
        var readState = conv.ReadStates.GetValueOrDefault(viewerId);
        var unreadCount = conv.Status == ChatConversationStatus.Direct
            ? await CountUnreadAsync(conv.Id, viewerId, readState?.LastReadCreatedAt, readState?.LastReadMessageId, ct)
            : 0;

        bool canSend;
        string? reason = null;
        if (conv.Status == ChatConversationStatus.Rejected)
        {
            canSend = false;
            reason = conv.RejectedBy == viewerId
                ? "Rechazaste esta solicitud de mensaje."
                : "El usuario rechazó tu solicitud de mensaje.";
        }
        else if (senderFollowsReceiver)
        {
            canSend = true;
        }
        else if (conv.Status == ChatConversationStatus.Direct && conv.AcceptedBy == viewerId)
        {
            canSend = true;
        }
        else
        {
            canSend = false;
            reason = "Debés seguir a este usuario para poder enviarle mensajes.";
        }

        return new ConversationDto(
            conv.Id,
            new ChatParticipantDto(otherUser.Id, otherUser.Username, otherUser.AvatarUrl),
            conv.CreatedAt,
            conv.LastMessage == null
                ? null
                : new ChatMessageDto(
                    conv.LastMessage.Id,
                    conv.Id,
                    conv.LastMessage.SenderId,
                    conv.LastMessage.SenderUsername,
                    conv.LastMessage.ClientMessageId,
                    conv.LastMessage.Text,
                    conv.LastMessage.CreatedAt
                ),
            unreadCount,
            readState?.LastReadMessageId,
            readState?.LastReadCreatedAt,
            conv.Status,
            conv.InitiatorId,
            canSend,
            reason
        );
    }

    private static ChatMessageDto MapMessage(ChatMessage m) => new(
        m.Id,
        m.ConversationId,
        m.SenderId,
        m.SenderUsername,
        m.ClientMessageId,
        m.Text,
        m.CreatedAt
    );
}
