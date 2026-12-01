using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using MongoDB.Bson;
using ProyectAPI.Controllers;
using ProyectAPI.DTOs;
using ProyectAPI.Hubs;
using ProyectAPI.Repositories;
using ProyectAPI.Services;

static class HubChecks
{
    public static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool condition, string name) { if (!condition) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
        var a = ObjectId.GenerateNewId().ToString();
        var b = ObjectId.GenerateNewId().ToString();
        var admin = ObjectId.GenerateNewId().ToString();
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("local-chat-test-signing-key-32-bytes-minimum"));
        string Token(string id, DateTime? expires = null) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            claims: [new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Role, id == admin ? "Admin" : "User")],
            expires: expires ?? DateTime.UtcNow.AddMinutes(5), signingCredentials: new(key, SecurityAlgorithms.HmacSha256)));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers().AddApplicationPart(typeof(ChatController).Assembly);
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new() { IssuerSigningKey = key, ValidateIssuer = false, ValidateAudience = false, ClockSkew = TimeSpan.Zero };
            options.Events = new JwtBearerEvents { OnMessageReceived = context => { context.Token = context.Request.Cookies["access_token"]; return Task.CompletedTask; } };
        });
        builder.Services.AddAuthorization();
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<IUserIdProvider, ChatUserIdProvider>();
        builder.Services.AddSingleton<IChatRepository, TestChatRepository>();
        builder.Services.AddSingleton<IUserRepository>(new TestUsers(a, b, admin));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ChatSendCoordinator>();
        builder.Services.AddSingleton<IChatPublisher, ChatPublisher>();
        builder.Services.AddScoped<ChatService>();
        await using var app = builder.Build();
        app.Use(ChatOriginPolicy.InvokeAsync);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapHub<ChatHub>("/hubs/chat", options => options.CloseOnAuthenticationExpiration = true);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            void As(string id) { http.DefaultRequestHeaders.Remove("Cookie"); http.DefaultRequestHeaders.Add("Cookie", "access_token=" + Token(id)); }
            Check((await http.GetAsync("/api/chats")).StatusCode == HttpStatusCode.Unauthorized, "HTTP requires authenticated session");
            As(a);
            var open = await http.PostAsJsonAsync("/api/chats/direct", new { recipientId = b });
            var chat = (await open.Content.ReadFromJsonAsync<ChatConversationDto>())!;
            Check(open.IsSuccessStatusCode && chat.Participant.Id == b, "HTTP open returns safe peer contract");
            var malformed = await http.PostAsJsonAsync("/api/chats/direct", new { recipientId = new { bad = true } });
            Check(malformed.StatusCode == HttpStatusCode.BadRequest && (await malformed.Content.ReadAsStringAsync()).Contains("invalid_request"), "malformed request returns structured chat error");
            await using var sa = await WireClient.ConnectAsync(address, Token(a));
            await using var sa2 = await WireClient.ConnectAsync(address, Token(a));
            await using var sb = await WireClient.ConnectAsync(address, Token(b));
            await using var sc = await WireClient.ConnectAsync(address, Token(admin));
            var reply = await sa.InvokeAsync("SendMessage", new ChatSendRequest(chat.Id, Guid.NewGuid().ToString(), "live <b>text</b>"));
            var message = reply.GetProperty("result").GetProperty("message");
            var messageId = message.GetProperty("id").GetString()!;
            var firstClientId = message.GetProperty("clientMessageId").GetString()!;
            await sb.EventAsync("MessageReceived");
            await sa2.EventAsync("MessageReceived");
            Check(message.GetProperty("senderId").GetString() == a && message.GetProperty("text").GetString() == "live <b>text</b>", "real WebSocket Hub persists and delivers participant message");
            for (var i = 0; i < 19; i++) await sa.InvokeAsync("SendMessage", new ChatSendRequest(chat.Id, Guid.NewGuid().ToString(), "burst " + i));
            var limited = await sa.InvokeAsync("SendMessage", new ChatSendRequest(chat.Id, Guid.NewGuid().ToString(), "too many"));
            Check(limited.GetProperty("result").GetProperty("error").GetProperty("code").GetString() == "rate_limited"
                && limited.GetProperty("result").GetProperty("error").GetProperty("retryAfterSeconds").GetInt32() >= 1, "Hub enforces per-user rate limit with retry delay");
            var retried = await sa.InvokeAsync("SendMessage", new ChatSendRequest(chat.Id, firstClientId, "live <b>text</b>"));
            Check(retried.GetProperty("result").GetProperty("message").GetProperty("id").GetString() == messageId, "Hub accepts idempotent retry after rate budget exhausted");
            var rejected = await sc.InvokeAsync("SendMessage", new ChatSendRequest(chat.Id, Guid.NewGuid().ToString(), "forbidden"));
            Check(rejected.GetProperty("result").GetProperty("error").GetProperty("code").GetString() == "chat_not_found", "administrator outsider cannot send through Hub");
            As(admin);
            Check((await http.GetAsync($"/api/chats/{chat.Id}/messages")).StatusCode == HttpStatusCode.NotFound, "administrator outsider cannot read HTTP history");
            Check((await http.PutAsJsonAsync($"/api/chats/{chat.Id}/read", new { messageId })).StatusCode == HttpStatusCode.NotFound, "administrator outsider cannot advance read state");
            var adminChat = (await (await http.PostAsJsonAsync("/api/chats/direct", new { recipientId = b })).Content.ReadFromJsonAsync<ChatConversationDto>())!;
            var adminMessage = await sc.InvokeAsync("SendMessage", new ChatSendRequest(adminChat.Id, Guid.NewGuid().ToString(), "participant admin"));
            Check(adminMessage.GetProperty("result").GetProperty("message").GetProperty("senderId").GetString() == admin, "administrator participant has ordinary chat access");
            As(b);
            Check((await http.PutAsJsonAsync($"/api/chats/{chat.Id}/read", new { messageId })).IsSuccessStatusCode, "participant advances read over HTTP");
            await sb.EventAsync("ReadStateUpdated");
            await Task.Delay(150);
            Check(!sc.Events.Any(x => x.GetProperty("arguments")[0].GetProperty("conversationId").GetString() == chat.Id)
                && !sa.Events.Any(x => x.GetProperty("target").GetString() == "ReadStateUpdated") && !sa2.Events.Any(x => x.GetProperty("target").GetString() == "ReadStateUpdated"), "outsider receives no foreign events and sender receives no read receipt");
            using var evil = new ClientWebSocket();
            evil.Options.SetRequestHeader("Cookie", "access_token=" + Token(a));
            evil.Options.SetRequestHeader("Origin", "https://untrusted.example.invalid");
            try { await evil.ConnectAsync(new Uri(address.Replace("http:", "ws:") + "/hubs/chat"), default); throw new Exception("Expected origin rejection"); }
            catch (WebSocketException) { Check(true, "WebSocket handshake rejects untrusted Origin"); }
            await using var expiring = await WireClient.ConnectAsync(address, Token(a, DateTime.UtcNow.AddSeconds(2)));
            await expiring.Closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Check(true, "SignalR closes connection at authentication expiration");
        }
        finally { await app.StopAsync(); }
        return checks;
    }
}

sealed class WireClient : IAsyncDisposable
{
    private readonly ClientWebSocket socket = new();
    private readonly Channel<JsonElement> incoming = Channel.CreateUnbounded<JsonElement>();
    private readonly CancellationTokenSource stopping = new();
    private Task? reader;
    private int invocation;
    public readonly List<JsonElement> Events = [];
    public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static async Task<WireClient> ConnectAsync(string address, string token)
    {
        var client = new WireClient();
        client.socket.Options.SetRequestHeader("Cookie", "access_token=" + token);
        client.socket.Options.SetRequestHeader("Origin", "http://localhost:5173");
        await client.socket.ConnectAsync(new Uri(address.Replace("http:", "ws:") + "/hubs/chat"), default);
        client.reader = client.ReadAsync();
        await client.SendAsync(new { protocol = "json", version = 1 });
        var handshake = await client.incoming.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        if (handshake.TryGetProperty("error", out _)) throw new Exception("Handshake failed");
        return client;
    }
    private Task SendAsync(object message) => socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, new JsonSerializerOptions(JsonSerializerDefaults.Web)) + '\u001e'), WebSocketMessageType.Text, true, stopping.Token);
    public async Task<JsonElement> InvokeAsync(string method, object argument)
    {
        var id = (++invocation).ToString();
        await SendAsync(new { type = 1, invocationId = id, target = method, arguments = new[] { argument } });
        return await NextAsync(x => x.TryGetProperty("invocationId", out var value) && value.GetString() == id);
    }
    public Task<JsonElement> EventAsync(string name) => NextAsync(x => x.TryGetProperty("target", out var value) && value.GetString() == name);
    private async Task<JsonElement> NextAsync(Func<JsonElement, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (true) { var item = await incoming.Reader.ReadAsync(timeout.Token); if (predicate(item)) return item; }
    }
    private async Task ReadAsync()
    {
        var buffer = new byte[32768];
        var pending = "";
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var read = await socket.ReceiveAsync(buffer, stopping.Token);
                if (read.MessageType == WebSocketMessageType.Close) break;
                pending += Encoding.UTF8.GetString(buffer, 0, read.Count);
                while (pending.IndexOf('\u001e') is var end && end >= 0)
                {
                    var value = JsonDocument.Parse(pending[..end]).RootElement.Clone();
                    pending = pending[(end + 1)..];
                    if (value.TryGetProperty("type", out var type) && type.GetInt32() == 1) { lock (Events) Events.Add(value); }
                    incoming.Writer.TryWrite(value);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
        finally { Closed.TrySetResult(); }
    }
    public async ValueTask DisposeAsync()
    {
        stopping.Cancel();
        socket.Abort();
        if (reader is not null) await reader;
        socket.Dispose();
        stopping.Dispose();
    }
}
