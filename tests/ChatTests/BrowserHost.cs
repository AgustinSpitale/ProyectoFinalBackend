using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using ProyectAPI.Controllers;
using ProyectAPI.DTOs;
using ProyectAPI.Hubs;
using ProyectAPI.Models;
using ProyectAPI.Repositories;
using ProyectAPI.Services;

// This test server binds only loopback and receives either explicitly isolated Atlas storage or in-memory storage.
static class BrowserHost
{
    public static Task RunAsync(AtlasDatabase fixture) => RunCoreAsync(new BrowserFixture(
        fixture.Name, fixture.A, fixture.B, fixture.Admin, fixture.ConversationId,
        new ChatRepository(fixture.Context), new UserRepository(fixture.Context)));

    public static async Task RunLocalAsync()
    {
        User User(string name, string role = "User") => new() { Id = MongoDB.Bson.ObjectId.GenerateNewId().ToString(), Username = name, Role = role };
        var a = User("Jugador A"); var b = User("Jugador B"); var admin = User("Administrador ajeno", "Admin");
        var repository = new TestChatRepository();
        var users = new BrowserUsers(a, b, admin);
        using var coordinator = new ChatSendCoordinator(TimeProvider.System);
        var service = new ChatService(repository, users, coordinator, new TestPublisher(), TimeProvider.System);
        var chat = await service.OpenAsync(a.Id, b.Id, default);
        await service.SendAsync(a.Id, new(chat.Id, Guid.NewGuid().ToString(), "Mensaje inicial de la prueba local"), default);
        await RunCoreAsync(new BrowserFixture("IN_MEMORY_ONLY", a, b, admin, chat.Id, repository, users));
    }

    private static async Task RunCoreAsync(BrowserFixture fixture)
    {
        const string address = "http://localhost:7040";
        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("disposable-browser-fixture-key-never-for-production-2026"));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:7040");
        builder.Services.AddControllers().AddApplicationPart(typeof(ChatController).Assembly)
            .ConfigureApplicationPartManager(manager => manager.FeatureProviders.Add(new FixtureControllers()));
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new() { IssuerSigningKey = signingKey, ValidateIssuer = false, ValidateAudience = false, ClockSkew = TimeSpan.Zero };
            options.Events = new JwtBearerEvents { OnMessageReceived = context => { context.Token = context.Request.Cookies["access_token"]; return Task.CompletedTask; } };
        });
        builder.Services.AddAuthorization();
        builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.WithOrigins(ChatOriginPolicy.AllowedOrigins).AllowAnyMethod().AllowAnyHeader().AllowCredentials()));
        builder.Services.AddSignalR(options => options.MaximumReceiveMessageSize = 16 * 1024);
        builder.Services.AddSingleton<IChatRepository>(fixture.Repository);
        builder.Services.AddSingleton<IUserRepository>(fixture.Users);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ChatSendCoordinator>();
        builder.Services.AddSingleton<IChatPublisher, ChatPublisher>();
        builder.Services.AddSingleton<IUserIdProvider, ChatUserIdProvider>();
        builder.Services.AddScoped<ChatService>();
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (context.Connection.RemoteIpAddress is not IPAddress ip || !IPAddress.IsLoopback(ip)) { context.Response.StatusCode = 403; return; }
            await next();
        });
        app.UseCors();
        app.Use(ChatOriginPolicy.InvokeAsync);
        app.UseAuthentication(); app.UseAuthorization();
        app.MapControllers();
        app.MapHub<ChatHub>("/hubs/chat", options => options.CloseOnAuthenticationExpiration = true);
        User? UserNamed(string name) => name switch { "a" => fixture.A, "b" => fixture.B, "admin" => fixture.Admin, _ => null };
        object SafeUser(User user) => new { user.Id, user.Username, user.Role };
        app.MapGet("/__fixture/login/{name}", (string name, HttpContext context) =>
        {
            var user = UserNamed(name); if (user is null) return Results.NotFound();
            var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(claims: [new Claim(ClaimTypes.NameIdentifier, user.Id), new Claim(ClaimTypes.Role, user.Role)], expires: DateTime.UtcNow.AddHours(1), signingCredentials: new(signingKey, SecurityAlgorithms.HmacSha256)));
            context.Response.Cookies.Append("access_token", token, new CookieOptions { HttpOnly = true, Secure = false, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = TimeSpan.FromHours(1) });
            return Results.Ok(new { user = SafeUser(user), fixture = true });
        });
        app.MapGet("/api/auth/me", async (HttpContext context, IUserRepository users) =>
        {
            var id = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            var user = id is null ? null : await users.GetByIdAsync(id, context.RequestAborted);
            return user is null ? Results.Unauthorized() : Results.Ok(new { user = SafeUser(user) });
        }).RequireAuthorization();
        app.MapPost("/api/auth/logout", (HttpContext context) => { context.Response.Cookies.Delete("access_token"); return Results.Ok(new { message = "Sesión cerrada" }); });
        app.MapGet("/api/teams", () => Results.Ok(Array.Empty<object>())).RequireAuthorization();
        app.MapGet("/api/points/me", () => Results.Ok(new { balance = 0, points = 0 })).RequireAuthorization();
        app.MapGet("/__fixture/metadata", () => Results.Ok(new { database = fixture.Name, address, a = SafeUser(fixture.A), b = SafeUser(fixture.B), admin = SafeUser(fixture.Admin), conversationId = fixture.ConversationId }));
        app.MapPost("/__fixture/send/{name}", async (string name, ChatSendRequest request, ChatService service, HttpContext context) =>
        {
            var user = UserNamed(name); if (user is null) return Results.NotFound();
            try { return Results.Ok(await service.SendAsync(user.Id, request, context.RequestAborted)); }
            catch (ChatOperationException error) { return Results.Json(new { code = error.Code, message = error.Message }, statusCode: error.StatusCode); }
        });
        app.MapPost("/__fixture/stop", () => { stop.TrySetResult(); return Results.Ok(new { stopping = true }); });
        await app.StartAsync();
        Console.WriteLine("BROWSER_FIXTURE_READY " + JsonSerializer.Serialize(new { address, api = address + "/api", database = fixture.Name, a = fixture.A.Id, b = fixture.B.Id, admin = fixture.Admin.Id, conversationId = fixture.ConversationId, login = address + "/__fixture/login/{a|b|admin}", send = address + "/__fixture/send/{a|b|admin}", stop = address + "/__fixture/stop" }));
        try { await stop.Task; }
        finally { await app.StopAsync(); }
    }
    private sealed class FixtureControllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in feature.Controllers.ToArray())
                if (controller.AsType() != typeof(ChatController) && controller.AsType() != typeof(ProfileController)) feature.Controllers.Remove(controller);
        }
    }
}

sealed record BrowserFixture(string Name, User A, User B, User Admin, string ConversationId, IChatRepository Repository, IUserRepository Users);

sealed class BrowserUsers(params User[] users) : IUserRepository
{
    public Task<User?> GetByIdAsync(string id, CancellationToken ct) => Task.FromResult(users.SingleOrDefault(x => x.Id == id));
    public Task UpdateAsync(User user, CancellationToken ct) => Task.CompletedTask;
    public Task<bool> ExistsByEmailAsync(string email, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> ExistsByUsernameAsync(string name, CancellationToken ct) => throw new NotSupportedException();
    public Task<User> CreateAsync(User user, CancellationToken ct) => throw new NotSupportedException();
    public Task<User?> GetByEmailAsync(string email, CancellationToken ct) => throw new NotSupportedException();
    public Task<User?> GetByUsernameAsync(string name, CancellationToken ct) => throw new NotSupportedException();
    public Task<List<User>> GetAllAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<List<InviteeDto>> SearchInviteesAsync(string name, CancellationToken ct) => throw new NotSupportedException();
}
