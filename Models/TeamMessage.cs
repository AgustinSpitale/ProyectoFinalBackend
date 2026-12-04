using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace ProyectAPI.Models;

[BsonIgnoreExtraElements]
public sealed class TeamMessage
{
    [BsonId]
    [BsonRepresentation(BsonType.ObjectId)]
    public string Id { get; set; } = string.Empty;

    [BsonRepresentation(BsonType.ObjectId)]
    public string TeamId { get; set; } = string.Empty;

    [BsonRepresentation(BsonType.ObjectId)]
    public string SenderId { get; set; } = string.Empty;

    public string SenderUsername { get; set; } = string.Empty;
    public string SenderRole { get; set; } = "Member";
    public string SenderAvatarUrl { get; set; } = string.Empty;
    public string ClientMessageId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string Type { get; set; } = "text";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
