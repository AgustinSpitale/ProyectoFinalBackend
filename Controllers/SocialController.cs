using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ProyectAPI.Services;

namespace ProyectAPI.Controllers;

[ApiController]
[Route("api/social")]
[Authorize]
public sealed class SocialController : ControllerBase
{
    private readonly SocialService _socialService;

    public SocialController(SocialService socialService)
    {
        _socialService = socialService;
    }

    private string? GetUserId() =>
        User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");

    [HttpGet("status/{targetId}")]
    public async Task<IActionResult> GetStatus(string targetId, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var status = await _socialService.GetFollowStatusAsync(userId, targetId, ct);
        return Ok(status);
    }

    [HttpPost("follow/{targetId}")]
    public async Task<IActionResult> Follow(string targetId, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        try
        {
            var status = await _socialService.FollowAsync(userId, targetId, ct);
            return Ok(status);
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

    [HttpDelete("follow/{targetId}")]
    [HttpPost("unfollow/{targetId}")]
    public async Task<IActionResult> Unfollow(string targetId, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        try
        {
            var status = await _socialService.UnfollowAsync(userId, targetId, ct);
            return Ok(status);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("followers/{targetId}")]
    public async Task<IActionResult> GetFollowers(string targetId, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var items = await _socialService.GetFollowersAsync(userId, targetId, ct);
        return Ok(items);
    }

    [HttpGet("following/{targetId}")]
    public async Task<IActionResult> GetFollowing(string targetId, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var items = await _socialService.GetFollowingAsync(userId, targetId, ct);
        return Ok(items);
    }

    [HttpGet("notifications")]
    public async Task<IActionResult> GetNotifications([FromQuery] int limit = 20, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var page = await _socialService.GetNotificationsAsync(userId, limit, ct);
        return Ok(page);
    }

    [HttpPut("notifications/{id}/read")]
    public async Task<IActionResult> MarkRead(string id, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        await _socialService.MarkNotificationReadAsync(userId, id, ct);
        return Ok(new { ok = true });
    }

    [HttpPut("notifications/read-all")]
    public async Task<IActionResult> MarkAllRead(CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        await _socialService.MarkAllNotificationsReadAsync(userId, ct);
        return Ok(new { ok = true });
    }
}
