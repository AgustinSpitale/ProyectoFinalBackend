using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ProyectAPI.DTOs;
using ProyectAPI.Services;

namespace ProyectAPI.Controllers;

[ApiController]
[Route("api/teams/{teamId}/chat")]
[Authorize]
public sealed class TeamChatController : ControllerBase
{
    private readonly TeamChatService _teamChatService;

    public TeamChatController(TeamChatService teamChatService)
    {
        _teamChatService = teamChatService;
    }

    private string? GetUserId() =>
        User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");

    [HttpGet]
    public async Task<IActionResult> GetMessages(
        string teamId,
        [FromQuery] string? before = null,
        [FromQuery] string? after = null,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        try
        {
            var page = await _teamChatService.GetMessagesAsync(userId, teamId, before, after, pageSize, ct);
            return Ok(page);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (UnauthorizedAccessException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ex.Message });
        }
    }

    [HttpPost]
    public async Task<IActionResult> SendMessage(
        string teamId,
        [FromBody] SendTeamMessageRequest dto,
        CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var result = await _teamChatService.SendMessageAsync(
            userId,
            teamId,
            dto.ClientMessageId ?? Guid.NewGuid().ToString("N"),
            dto.Text,
            ct);

        if (result.Error != null)
        {
            var status = result.Error.Code switch
            {
                "not_found" => StatusCodes.Status404NotFound,
                "forbidden" => StatusCodes.Status403Forbidden,
                _ => StatusCodes.Status400BadRequest
            };
            return StatusCode(status, new { code = result.Error.Code, message = result.Error.Message });
        }

        return Ok(result.Message);
    }

    public sealed record SendTeamMessageRequest(string Text, string? ClientMessageId = null);
}
