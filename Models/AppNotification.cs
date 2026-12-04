using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ProyectAPI.Models;

[BsonIgnoreExtraElements]
public sealed class AppNotification
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = string.Empty;

    [BsonRepresentation(BsonType.ObjectId)]
    public string RecipientId { get; set; } = string.Empty;

    [BsonRepresentation(BsonType.ObjectId)]
    public string ActorId { get; set; } = string.Empty;

    public string ActorUsername { get; set; } = string.Empty;
    public string ActorAvatarUrl { get; set; } = string.Empty;

    // "follow" | "message_request" | "message_request_accepted"
    public string Type { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? ReferenceId { get; set; }
    public bool Read { get; set; } = false;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
