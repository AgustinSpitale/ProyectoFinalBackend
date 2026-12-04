using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ProyectAPI.Services;

namespace ProyectAPI.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class UsersController : ControllerBase
{
    private readonly SocialService _socialService;

    public UsersController(SocialService socialService)
    {
        _socialService = socialService;
    }

    // Búsqueda de usuarios para ver perfiles, seguir e invitar a equipos (RF-11, RF-35)
    [HttpGet("search")]
    public async Task<IActionResult> Search(
        [FromQuery] string? query,
        [FromQuery] int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub") ?? string.Empty;
        var results = await _socialService.SearchPlayersAsync(userId, query, limit, cancellationToken);
        return Ok(results);
    }
}
