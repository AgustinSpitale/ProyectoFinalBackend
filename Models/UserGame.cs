using MongoDB.Bson.Serialization.Attributes;

namespace ProyectAPI.Models;

[BsonIgnoreExtraElements]
public class UserGame
{
    public string GameName { get; set; } = string.Empty;
    public string InGameName { get; set; } = string.Empty;
    public string Rank { get; set; } = string.Empty;
}