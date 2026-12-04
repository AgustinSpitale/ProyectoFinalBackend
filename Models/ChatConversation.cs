using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ProyectAPI.Models;

[BsonIgnoreExtraElements]
public sealed class ChatConversation
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = string.Empty;

    public string ParticipantKey { get; set; } = string.Empty;
    public List<string> ParticipantIds { get; set; } = new();

    // "direct" | "pending" | "rejected"
    public string Status { get; set; } = ChatConversationStatus.Direct;
    public string InitiatorId { get; set; } = string.Empty;
    public string? AcceptedBy { get; set; }
    public string? RejectedBy { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ChatMessageSnapshot? LastMessage { get; set; }
    public Dictionary<string, ConversationReadState> ReadStates { get; set; } = new();
}

public static class ChatConversationStatus
{
    public const string Direct = "direct";
    public const string Pending = "pending";
    public const string Rejected = "rejected";
}

[BsonIgnoreExtraElements]
public sealed class ChatMessageSnapshot
{
    public string Id { get; set; } = string.Empty;
    public string SenderId { get; set; } = string.Empty;
    public string SenderUsername { get; set; } = string.Empty;
    public string ClientMessageId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

[BsonIgnoreExtraElements]
public sealed class ConversationReadState
{
    public string LastReadMessageId { get; set; } = string.Empty;
    public DateTime LastReadCreatedAt { get; set; }
}
