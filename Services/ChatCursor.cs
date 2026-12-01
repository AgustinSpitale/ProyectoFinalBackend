using System.Globalization;
using System.Text;
using MongoDB.Bson;
namespace ProyectAPI.Services;

public sealed record ChatCursor(DateTime CreatedAt, string Id)
{
    public string Encode() => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{CreatedAt.Ticks}:{Id}"));
    public static ChatCursor? Parse(string? value)
    {
        if (value is null) return null;
        try
        {
            if (value.Length > 128) throw new FormatException();
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(value)).Split(':');
            if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks < DateTime.UnixEpoch.Ticks || ticks > DateTime.MaxValue.Ticks || !ObjectId.TryParse(parts[1], out var id)) throw new FormatException();
            return new(new DateTime(ticks, DateTimeKind.Utc), id.ToString());
        }
        catch (Exception e) when (e is FormatException or ArgumentException)
        { throw new ChatOperationException("invalid_cursor", "Cursor inválido."); }
    }
    public static int Compare(DateTime time, string id, ChatCursor cursor)
    {
        var result = time.CompareTo(cursor.CreatedAt);
        return result == 0 ? StringComparer.Ordinal.Compare(id, cursor.Id) : result;
    }
}
