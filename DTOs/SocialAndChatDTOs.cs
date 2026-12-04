namespace ProyectAPI.DTOs;

public sealed record FollowStatusDto(
    bool IsFollowing,
    bool FollowsMe,
    bool MutualFollow,
    int FollowersCount,
    int FollowingCount
);

public sealed record PlayerSearchResultDto(
    string Id,
    string Username,
    string AvatarUrl,
    List<PlayerGameSummaryDto> Games,
    int FollowersCount,
    int FollowingCount,
    bool IsFollowing,
    bool FollowsMe,
    bool MutualFollow
);

public sealed record PlayerGameSummaryDto(
    string GameName,
    string InGameName,
    string Rank
);

public sealed record FollowListItemDto(
    string Id,
    string Username,
    string AvatarUrl,
    bool IsFollowing,
    bool FollowsMe
);

public sealed record NotificationDto(
    string Id,
    string Type,
    string ActorId,
    string ActorUsername,
    string ActorAvatarUrl,
    string Message,
    string? ReferenceId,
    bool Read,
    DateTime CreatedAt
);

public sealed record NotificationsPageDto(
    List<NotificationDto> Items,
    int UnreadCount
);

public sealed record DirectConversationRequest(string RecipientId);

public sealed record MarkReadRequest(string MessageId);

public sealed record RespondMessageRequestDto(string Action);

public sealed record ChatParticipantDto(
    string Id,
    string Username,
    string AvatarUrl
);

public sealed record ChatMessageDto(
    string Id,
    string ConversationId,
    string SenderId,
    string SenderUsername,
    string ClientMessageId,
    string Text,
    DateTime CreatedAt
);

public sealed record ConversationDto(
    string Id,
    ChatParticipantDto Participant,
    DateTime CreatedAt,
    ChatMessageDto? LastMessage,
    int UnreadCount,
    string? LastReadMessageId,
    DateTime? LastReadCreatedAt,
    string Status,
    string InitiatorId,
    bool CanSend,
    string? CannotSendReason
);

public sealed record ConversationsPageDto(
    List<ConversationDto> Items,
    int TotalUnreadCount,
    int PendingRequestsCount,
    string? NextCursor
);

public sealed record MessagesPageDto(
    List<ChatMessageDto> Items,
    bool HasMore,
    string? OldestCursor,
    string? NewestCursor
);

public sealed record ReadStateDto(
    string ConversationId,
    string LastReadMessageId,
    DateTime LastReadCreatedAt,
    int UnreadCount
);

public sealed record ChatHubErrorDto(
    string Code,
    string Message,
    int? RetryAfterSeconds = null
);

public sealed record SendMessageInput(
    string ConversationId,
    string ClientMessageId,
    string Text
);

public sealed record SendMessageResult(
    ChatMessageDto? Message,
    ChatHubErrorDto? Error
);

public sealed record TeamMessageDto(
    string Id,
    string TeamId,
    string SenderId,
    string SenderUsername,
    string SenderRole,
    string SenderAvatarUrl,
    string ClientMessageId,
    string Text,
    string Type,
    DateTime CreatedAt
);

public sealed record TeamChatSummaryDto(
    string Id,
    string Name,
    string Tag,
    string LogoUrl,
    string GameName,
    int MemberCount
);

public sealed record TeamMessagesPageDto(
    List<TeamMessageDto> Items,
    bool HasMore,
    string? OldestCursor,
    string? NewestCursor,
    TeamChatSummaryDto Team
);

public sealed record SendTeamMessageInput(
    string TeamId,
    string ClientMessageId,
    string Text
);

public sealed record SendTeamMessageResult(
    TeamMessageDto? Message,
    ChatHubErrorDto? Error
);
