using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ProyectAPI.DTOs;
using ProyectAPI.Services;

namespace ProyectAPI.Controllers;

[ApiController]
[Route("api/chats")]
[Authorize]
public sealed class ChatsController : ControllerBase
{
    private readonly DirectChatService _chatService;

    public ChatsController(DirectChatService chatService)
    {
        _chatService = chatService;
    }

    private string? GetUserId() =>
        User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");

    [HttpPost("direct")]
    public async Task<IActionResult> CreateOrGetDirect(
        [FromBody] DirectConversationRequest request,
        CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        try
        {
            var conversation = await _chatService.GetOrCreateDirectConversationAsync(userId, request.RecipientId, ct);
            return Ok(conversation);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "follow_required", message = ex.Message });
        }
    }

    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? cursor = null,
        [FromQuery] int pageSize = 30,
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var page = await _chatService.GetConversationsAsync(userId, cursor, pageSize, ct);
        return Ok(page);
    }

    [HttpGet("requests")]
    public async Task<IActionResult> GetRequests(CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var requests = await _chatService.GetMessageRequestsAsync(userId, ct);
        return Ok(requests);
    }

    [HttpPost("requests/{conversationId}/respond")]
    public async Task<IActionResult> RespondToRequest(
        string conversationId,
        [FromBody] RespondMessageRequestDto dto,
        CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var action = (dto.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (action is not ("accept" or "aceptar" or "reject" or "rechazar"))
        {
            return BadRequest(new { message = "Acción inválida. Usá 'accept' o 'reject'." });
        }

        var accept = action is "accept" or "aceptar";

        try
        {
            var updated = await _chatService.RespondToRequestAsync(userId, conversationId, accept, ct);
            return Ok(updated);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("{id}/messages")]
    public async Task<IActionResult> GetMessages(
        string id,
        [FromQuery] string? before = null,
        [FromQuery] string? after = null,
        [FromQuery] int pageSize = 30,
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        try
        {
            var page = await _chatService.GetMessagesAsync(userId, id, before, after, pageSize, ct);
            return Ok(page);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }

    [HttpPost("{id}/messages")]
    public async Task<IActionResult> SendMessageRest(
        string id,
        [FromBody] SendMessageInput input,
        CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var result = await _chatService.SendMessageAsync(userId, id, input.ClientMessageId, input.Text, ct);
        if (result.Error != null)
        {
            var status = result.Error.Code switch
            {
                "not_found" => StatusCodes.Status404NotFound,
                "follow_required" or "rejected" or "forbidden" => StatusCodes.Status403Forbidden,
                _ => StatusCodes.Status400BadRequest
            };
            return StatusCode(status, new { code = result.Error.Code, message = result.Error.Message });
        }

        return Ok(result.Message);
    }

    [HttpPut("{id}/read")]
    public async Task<IActionResult> MarkRead(
        string id,
        [FromBody] MarkReadRequest request,
        CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        try
        {
            var state = await _chatService.MarkAsReadAsync(userId, id, request.MessageId, ct);
            return Ok(state);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { message = ex.Message });
        }
    }
}
