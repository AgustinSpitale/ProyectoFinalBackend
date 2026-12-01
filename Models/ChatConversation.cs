using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
namespace ProyectAPI.Models;

public sealed class ChatConversation
{
    [BsonId, BsonRepresentation(BsonType.ObjectId)] public string Id { get; set; } = ObjectId.GenerateNewId().ToString();
    public string ParticipantKey { get; set; } = "";
    public string[] ParticipantIds { get; set; } = [];
    public DateTime CreatedAt { get; set; }
}

public sealed class ChatMessage
{
    [BsonId, BsonRepresentation(BsonType.ObjectId)] public string Id { get; set; } = ObjectId.GenerateNewId().ToString();
    [BsonRepresentation(BsonType.ObjectId)] public string ConversationId { get; set; } = "";
    public string SenderId { get; set; } = "";
    public string ClientMessageId { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public sealed class ChatReadMarker
{
    [BsonId] public string Id { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public string UserId { get; set; } = "";
    public DateTime? LastReadCreatedAt { get; set; }
    [BsonRepresentation(BsonType.ObjectId)] public string? LastReadMessageId { get; set; }
}
