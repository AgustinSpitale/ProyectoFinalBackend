using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using ProyectAPI.DTOs;
using ProyectAPI.Services;
namespace ProyectAPI.Controllers;

[ApiController, Authorize, Route("api/chats"), ChatExceptionFilter, ChatValidationFilter]
public sealed class ChatController(ChatService chat) : ControllerBase
{
    private string UserId => ChatService.Identity(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"));
    [HttpPost("direct")]
    public async Task<ActionResult<ChatConversationDto>> Open(ChatOpenRequest request, CancellationToken ct) => Ok(await chat.OpenAsync(UserId, request.RecipientId, ct));
    [HttpGet]
    public async Task<ActionResult<ChatConversationPage>> List([FromQuery] string? cursor, CancellationToken ct, [FromQuery] int pageSize = 30) => Ok(await chat.ListAsync(UserId, pageSize, cursor, ct));
    [HttpGet("{id}/messages")]
    public async Task<ActionResult<ChatMessagePage>> Messages(string id, [FromQuery] string? before, [FromQuery] string? after, CancellationToken ct, [FromQuery] int pageSize = 30) => Ok(await chat.MessagesAsync(UserId, id, pageSize, before, after, ct));
    [HttpPut("{id}/read")]
    public async Task<ActionResult<ChatReadState>> Read(string id, ChatReadRequest request, CancellationToken ct) => Ok(await chat.ReadAsync(UserId, id, request.MessageId, ct));
}

public sealed class ChatExceptionFilterAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not ChatOperationException error) return;
        context.Result = new ObjectResult(new { code = error.Code, message = error.Message }) { StatusCode = error.StatusCode };
        context.ExceptionHandled = true;
    }
}

public sealed class ChatValidationFilterAttribute : ActionFilterAttribute
{
    public ChatValidationFilterAttribute() => Order = int.MinValue;
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!context.ModelState.IsValid)
            context.Result = new BadRequestObjectResult(new { code = "invalid_request", message = "Solicitud inválida." });
    }
}
