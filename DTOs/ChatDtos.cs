namespace ProyectAPI.DTOs;

public sealed record ChatPeer(string Id, string Username, string AvatarUrl);
public sealed record ChatMessageDto(string Id, string ConversationId, string SenderId, string ClientMessageId, string Text, DateTime CreatedAt);
public sealed record ChatConversationDto(string Id, ChatPeer Participant, DateTime CreatedAt, ChatMessageDto? LastMessage, long UnreadCount, string? LastReadMessageId, DateTime? LastReadCreatedAt);
public sealed record ChatReadState(string ConversationId, string? LastReadMessageId, DateTime? LastReadCreatedAt, long UnreadCount);
public sealed record ChatConversationPage(IReadOnlyList<ChatConversationDto> Items, string? NextCursor, long TotalUnreadCount);
public sealed record ChatMessagePage(IReadOnlyList<ChatMessageDto> Items, bool HasMore, string? OldestCursor, string? NewestCursor);
public sealed record ChatOpenRequest(string? RecipientId);
public sealed record ChatReadRequest(string? MessageId);
public sealed record ChatSendRequest(string? ConversationId, string? ClientMessageId, string? Text);
public sealed record ChatError(string Code, string Message, int? RetryAfterSeconds = null);
public sealed record ChatSendResult(ChatMessageDto? Message, ChatError? Error);
