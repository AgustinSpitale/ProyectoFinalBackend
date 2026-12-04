using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using ProyectAPI.DTOs;
using ProyectAPI.Services;

namespace ProyectAPI.Hubs;

[Authorize]
public sealed class ChatHub : Hub
{
    private readonly DirectChatService _directChatService;
    private readonly TeamChatService _teamChatService;

    public ChatHub(DirectChatService directChatService, TeamChatService teamChatService)
    {
        _directChatService = directChatService;
        _teamChatService = teamChatService;
    }

    public static string UserGroup(string userId) => $"user:{userId}";
    public static string TeamGroup(string teamId) => $"team:{teamId}";

    private string? GetUserId() =>
        Context.User?.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? Context.User?.FindFirstValue("sub");

    public override async Task OnConnectedAsync()
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId))
        {
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId));

        var teamIds = await _teamChatService.GetUserTeamIdsAsync(userId, Context.ConnectionAborted);
        foreach (var teamId in teamIds)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, TeamGroup(teamId));
        }

        await base.OnConnectedAsync();
    }

    public async Task<bool> JoinTeamChat(string teamId)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(teamId))
            return false;

        var isMember = await _teamChatService.IsMemberAsync(userId, teamId, Context.ConnectionAborted);
        if (!isMember) return false;

        await Groups.AddToGroupAsync(Context.ConnectionId, TeamGroup(teamId));
        return true;
    }

    public async Task LeaveTeamChat(string teamId)
    {
        if (string.IsNullOrWhiteSpace(teamId)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, TeamGroup(teamId));
    }

    public async Task<SendMessageResult> SendMessage(SendMessageInput input)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId))
        {
            return new SendMessageResult(null, new ChatHubErrorDto("unauthorized", "Sesión inválida."));
        }

        return await _directChatService.SendMessageAsync(
            userId,
            input.ConversationId,
            input.ClientMessageId,
            input.Text,
            Context.ConnectionAborted);
    }

    public async Task<SendTeamMessageResult> SendTeamMessage(SendTeamMessageInput input)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId))
        {
            return new SendTeamMessageResult(null, new ChatHubErrorDto("unauthorized", "Sesión inválida."));
        }

        return await _teamChatService.SendMessageAsync(
            userId,
            input.TeamId,
            input.ClientMessageId,
            input.Text,
            Context.ConnectionAborted);
    }
}
