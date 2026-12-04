using Microsoft.AspNetCore.SignalR;
using MongoDB.Bson;
using MongoDB.Driver;
using ProyectAPI.DTOs;
using ProyectAPI.Hubs;
using ProyectAPI.Infrastructure;
using ProyectAPI.Models;
using ProyectAPI.Repositories;

namespace ProyectAPI.Services;

public sealed class TeamChatService
{
    private readonly ITeamRepository _teamRepository;
    private readonly IUserRepository _userRepository;
    private readonly IMongoCollection<TeamMessage> _teamMessages;
    private readonly IHubContext<ChatHub> _hubContext;
    private readonly Lazy<Task> _indexesInitialization;

    public TeamChatService(
        MongoDbContext context,
        ITeamRepository teamRepository,
        IUserRepository userRepository,
        IHubContext<ChatHub> hubContext)
    {
        _teamRepository = teamRepository;
        _userRepository = userRepository;
        _teamMessages = context.Database.GetCollection<TeamMessage>("team_messages");
        _hubContext = hubContext;
        _indexesInitialization = new Lazy<Task>(CreateIndexesAsync);
    }

    private Task CreateIndexesAsync() =>
        _teamMessages.Indexes.CreateManyAsync(
        [
            new CreateIndexModel<TeamMessage>(
                Builders<TeamMessage>.IndexKeys
                    .Ascending(m => m.TeamId)
                    .Ascending(m => m.CreatedAt)
                    .Ascending(m => m.Id),
                new CreateIndexOptions { Name = "team_messages_team_created" }
            ),
            new CreateIndexModel<TeamMessage>(
                Builders<TeamMessage>.IndexKeys
                    .Ascending(m => m.TeamId)
                    .Ascending(m => m.SenderId)
                    .Ascending(m => m.ClientMessageId),
                new CreateIndexOptions { Name = "team_messages_idempotency_unique", Unique = true }
            )
        ]);

    private Task EnsureIndexesAsync(CancellationToken ct) =>
        _indexesInitialization.Value.WaitAsync(ct);

    public async Task<bool> IsMemberAsync(string userId, string teamId, CancellationToken ct)
    {
        if (!ObjectId.TryParse(teamId, out _)) return false;
        var team = await _teamRepository.GetByIdAsync(teamId, ct);
        return team != null && team.Members.Any(m => m.UserId == userId);
    }

    public async Task<List<string>> GetUserTeamIdsAsync(string userId, CancellationToken ct)
    {
        var teams = await _teamRepository.GetAllAsync(ct);
        return teams
            .Where(t => t.Members.Any(m => m.UserId == userId))
            .Select(t => t.Id)
            .ToList();
    }

    public async Task<TeamMessagesPageDto> GetMessagesAsync(
        string userId,
        string teamId,
        string? before,
        string? after,
        int pageSize,
        CancellationToken ct)
    {
        if (!ObjectId.TryParse(teamId, out _))
            throw new KeyNotFoundException("Equipo no encontrado.");

        var team = await _teamRepository.GetByIdAsync(teamId, ct);
        if (team == null)
            throw new KeyNotFoundException("Equipo no encontrado.");

        if (!team.Members.Any(m => m.UserId == userId))
            throw new UnauthorizedAccessException("Solo los integrantes del equipo pueden acceder al chat del equipo.");

        await EnsureIndexesAsync(ct);

        var size = Math.Clamp(pageSize, 1, 50);
        var summary = new TeamChatSummaryDto(
            team.Id,
            team.Name,
            team.Tag,
            team.LogoUrl,
            team.GameName,
            team.Members.Count
        );

        if (!string.IsNullOrWhiteSpace(after))
        {
            var anchor = ObjectId.TryParse(after, out _)
                ? await _teamMessages.Find(m => m.Id == after && m.TeamId == teamId).FirstOrDefaultAsync(ct)
                : null;

            var filter = Builders<TeamMessage>.Filter.Eq(m => m.TeamId, teamId);
            if (anchor != null)
            {
                filter = Builders<TeamMessage>.Filter.And(
                    filter,
                    Builders<TeamMessage>.Filter.Or(
                        Builders<TeamMessage>.Filter.Gt(m => m.CreatedAt, anchor.CreatedAt),
                        Builders<TeamMessage>.Filter.And(
                            Builders<TeamMessage>.Filter.Eq(m => m.CreatedAt, anchor.CreatedAt),
                            Builders<TeamMessage>.Filter.Gt(m => m.Id, anchor.Id)
                        )
                    )
                );
            }

            var asc = await _teamMessages.Find(filter)
                .SortBy(m => m.CreatedAt)
                .ThenBy(m => m.Id)
                .Limit(size + 1)
                .ToListAsync(ct);

            var hasMore = asc.Count > size;
            var items = asc.Take(size).Select(MapMessage).ToList();
            return new TeamMessagesPageDto(
                items,
                hasMore,
                items.Count > 0 ? items[0].Id : null,
                items.Count > 0 ? items[^1].Id : null,
                summary
            );
        }

        var beforeFilter = Builders<TeamMessage>.Filter.Eq(m => m.TeamId, teamId);
        if (!string.IsNullOrWhiteSpace(before) && ObjectId.TryParse(before, out _))
        {
            var anchor = await _teamMessages.Find(m => m.Id == before && m.TeamId == teamId).FirstOrDefaultAsync(ct);
            if (anchor != null)
            {
                beforeFilter = Builders<TeamMessage>.Filter.And(
                    beforeFilter,
                    Builders<TeamMessage>.Filter.Or(
                        Builders<TeamMessage>.Filter.Lt(m => m.CreatedAt, anchor.CreatedAt),
                        Builders<TeamMessage>.Filter.And(
                            Builders<TeamMessage>.Filter.Eq(m => m.CreatedAt, anchor.CreatedAt),
                            Builders<TeamMessage>.Filter.Lt(m => m.Id, anchor.Id)
                        )
                    )
                );
            }
        }

        var desc = await _teamMessages.Find(beforeFilter)
            .SortByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Limit(size + 1)
            .ToListAsync(ct);

        var hasOlder = desc.Count > size;
        var page = desc.Take(size).Reverse().Select(MapMessage).ToList();
        return new TeamMessagesPageDto(
            page,
            hasOlder,
            page.Count > 0 ? page[0].Id : null,
            page.Count > 0 ? page[^1].Id : null,
            summary
        );
    }

    public async Task<SendTeamMessageResult> SendMessageAsync(
        string userId,
        string teamId,
        string clientMessageId,
        string text,
        CancellationToken ct)
    {
        if (!ObjectId.TryParse(teamId, out _))
            return new SendTeamMessageResult(null, new ChatHubErrorDto("not_found", "Equipo no encontrado."));

        if (string.IsNullOrWhiteSpace(text))
            return new SendTeamMessageResult(null, new ChatHubErrorDto("validation", "Escribí un mensaje."));

        if (text.Length > 2000)
            return new SendTeamMessageResult(null, new ChatHubErrorDto("validation", "El mensaje puede tener hasta 2000 caracteres."));

        var team = await _teamRepository.GetByIdAsync(teamId, ct);
        if (team == null)
            return new SendTeamMessageResult(null, new ChatHubErrorDto("not_found", "Equipo no encontrado."));

        var member = team.Members.FirstOrDefault(m => m.UserId == userId);
        if (member == null)
            return new SendTeamMessageResult(null, new ChatHubErrorDto("forbidden", "Solo los integrantes pueden escribir en el chat del equipo."));

        var user = await _userRepository.GetByIdAsync(userId, ct);
        if (user == null || !user.IsActive)
            return new SendTeamMessageResult(null, new ChatHubErrorDto("forbidden", "Usuario inactivo o no encontrado."));

        await EnsureIndexesAsync(ct);

        var safeClientMsgId = string.IsNullOrWhiteSpace(clientMessageId)
            ? Guid.NewGuid().ToString("N")
            : clientMessageId.Trim();

        var existing = await _teamMessages
            .Find(m => m.TeamId == teamId && m.SenderId == userId && m.ClientMessageId == safeClientMsgId)
            .FirstOrDefaultAsync(ct);

        if (existing != null)
        {
            return new SendTeamMessageResult(MapMessage(existing), null);
        }

        var role = team.CaptainId == userId ? "Captain" : (string.IsNullOrWhiteSpace(member.Role) ? "Member" : member.Role);

        var msg = new TeamMessage
        {
            TeamId = teamId,
            SenderId = userId,
            SenderUsername = user.Username,
            SenderRole = role,
            SenderAvatarUrl = user.AvatarUrl,
            ClientMessageId = safeClientMsgId,
            Text = text,
            Type = "text",
            CreatedAt = DateTime.UtcNow
        };

        try
        {
            await _teamMessages.InsertOneAsync(msg, cancellationToken: ct);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            var dup = await _teamMessages
                .Find(m => m.TeamId == teamId && m.SenderId == userId && m.ClientMessageId == safeClientMsgId)
                .FirstOrDefaultAsync(ct);
            if (dup != null) return new SendTeamMessageResult(MapMessage(dup), null);
            throw;
        }

        var dto = MapMessage(msg);
        await _hubContext.Clients.Group(ChatHub.TeamGroup(teamId))
            .SendAsync("TeamMessageReceived", dto, ct);

        return new SendTeamMessageResult(dto, null);
    }

    private static TeamMessageDto MapMessage(TeamMessage m) => new(
        m.Id,
        m.TeamId,
        m.SenderId,
        m.SenderUsername,
        m.SenderRole,
        m.SenderAvatarUrl,
        m.ClientMessageId,
        m.Text,
        m.Type,
        m.CreatedAt
    );
}
