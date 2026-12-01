using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using MongoDB.Bson;
using ProyectAPI.DTOs;
using ProyectAPI.Services;
namespace ProyectAPI.Hubs;

[Authorize]
public sealed class ChatHub(ChatService chat) : Hub
{
    public override Task OnConnectedAsync()
    {
        if (Context.UserIdentifier is null) { Context.Abort(); return Task.CompletedTask; }
        return base.OnConnectedAsync();
    }
    public async Task<ChatSendResult> SendMessage(ChatSendRequest? request)
    {
        try
        {
            if (request is null) throw new ChatOperationException("invalid_request", "Solicitud inválida.");
            return new(await chat.SendAsync(ChatService.Identity(Context.UserIdentifier), request, Context.ConnectionAborted), null);
        }
        catch (ChatOperationException e) { return new(null, new(e.Code, e.Message, e.RetryAfterSeconds)); }
        catch (Exception) { return new(null, new("chat_unavailable", "No se pudo procesar el mensaje. Puedes reintentar con la misma clave.")); }
    }
}

public sealed class ChatUserIdProvider : IUserIdProvider
{
    public string? GetUserId(HubConnectionContext connection)
    {
        var id = connection.User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? connection.User?.FindFirstValue("sub");
        return ObjectId.TryParse(id, out var parsed) ? parsed.ToString() : null;
    }
}

public sealed class ChatPublisher(IHubContext<ChatHub> hub) : IChatPublisher
{
    public Task MessageAsync(string[] users, ChatMessageDto message, CancellationToken ct) => hub.Clients.Users(users).SendAsync("MessageReceived", message, ct);
    public Task ReadAsync(string userId, ChatReadState state, CancellationToken ct) => hub.Clients.User(userId).SendAsync("ReadStateUpdated", state, ct);
}
