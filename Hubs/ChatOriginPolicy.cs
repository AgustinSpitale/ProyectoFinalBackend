namespace ProyectAPI.Hubs;

public static class ChatOriginPolicy
{
    public static readonly string[] AllowedOrigins = ["http://localhost:3000", "http://localhost:5173", "http://localhost:4200", "http://127.0.0.1:5500"];
    public static bool Allows(string origin) => AllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase);
    public static async Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        // CORS alone does not protect cookie-authenticated WebSocket handshakes.
        if (context.Request.Path.StartsWithSegments("/hubs/chat") && context.Request.Headers.TryGetValue("Origin", out var origin) && !Allows(origin.ToString()))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { code = "invalid_origin", message = "Origen no permitido." });
            return;
        }
        await next();
        if ((context.Request.Path.StartsWithSegments("/hubs/chat") || context.Request.Path.StartsWithSegments("/api/chats"))
            && context.Response.StatusCode == StatusCodes.Status401Unauthorized && !context.Response.HasStarted)
            await context.Response.WriteAsJsonAsync(new { code = "unauthorized", message = "Sesión inválida o expirada." });
    }
}
