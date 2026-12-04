using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using MongoDB.Bson;
using MongoDB.Driver;
using ProyectAPI.DTOs;
using ProyectAPI.Hubs;
using ProyectAPI.Infrastructure;
using ProyectAPI.Models;

namespace ProyectAPI.Services;

public sealed class SocialService
{
    private readonly IMongoCollection<User> _users;
    private readonly IMongoCollection<UserFollow> _follows;
    private readonly IMongoCollection<AppNotification> _notifications;
    private readonly IMongoCollection<ChatConversation> _conversations;
    private readonly IHubContext<ChatHub> _hubContext;
    private readonly Lazy<Task> _indexesInitialization;

    public SocialService(MongoDbContext context, IHubContext<ChatHub> hubContext)
    {
        _users = context.Database.GetCollection<User>("users");
        _follows = context.Database.GetCollection<UserFollow>("user_follows");
        _notifications = context.Database.GetCollection<AppNotification>("notifications");
        _conversations = context.Database.GetCollection<ChatConversation>("conversations");
        _hubContext = hubContext;
        _indexesInitialization = new Lazy<Task>(CreateIndexesAsync);
    }

    private async Task CreateIndexesAsync()
    {
        await _follows.Indexes.CreateManyAsync(
        [
            new CreateIndexModel<UserFollow>(
                Builders<UserFollow>.IndexKeys
                    .Ascending(f => f.FollowerId)
                    .Ascending(f => f.TargetId),
                new CreateIndexOptions { Name = "user_follows_pair_unique", Unique = true }
            ),
            new CreateIndexModel<UserFollow>(
                Builders<UserFollow>.IndexKeys.Ascending(f => f.TargetId),
                new CreateIndexOptions { Name = "user_follows_target" }
            )
        ]);

        await _notifications.Indexes.CreateOneAsync(
            new CreateIndexModel<AppNotification>(
                Builders<AppNotification>.IndexKeys
                    .Ascending(n => n.RecipientId)
                    .Descending(n => n.CreatedAt),
                new CreateIndexOptions { Name = "notifications_recipient_created" }
            )
        );
    }

    private Task EnsureIndexesAsync(CancellationToken ct) =>
        _indexesInitialization.Value.WaitAsync(ct);

    public async Task<bool> IsFollowingAsync(string followerId, string targetId, CancellationToken ct)
    {
        if (!ObjectId.TryParse(followerId, out _) || !ObjectId.TryParse(targetId, out _))
            return false;

        await EnsureIndexesAsync(ct);
        return await _follows.Find(f => f.FollowerId == followerId && f.TargetId == targetId)
            .AnyAsync(ct);
    }

    public async Task<FollowStatusDto> GetFollowStatusAsync(string viewerId, string targetId, CancellationToken ct)
    {
        await EnsureIndexesAsync(ct);

        var followersCount = (int)await _follows.CountDocumentsAsync(f => f.TargetId == targetId, cancellationToken: ct);
        var followingCount = (int)await _follows.CountDocumentsAsync(f => f.FollowerId == targetId, cancellationToken: ct);

        if (string.IsNullOrWhiteSpace(viewerId) || viewerId == targetId || !ObjectId.TryParse(viewerId, out _) || !ObjectId.TryParse(targetId, out _))
        {
            return new FollowStatusDto(false, false, false, followersCount, followingCount);
        }

        var isFollowing = await _follows.Find(f => f.FollowerId == viewerId && f.TargetId == targetId).AnyAsync(ct);
        var followsMe = await _follows.Find(f => f.FollowerId == targetId && f.TargetId == viewerId).AnyAsync(ct);

        return new FollowStatusDto(
            isFollowing,
            followsMe,
            isFollowing && followsMe,
            followersCount,
            followingCount
        );
    }

    public async Task<FollowStatusDto> FollowAsync(string followerId, string targetId, CancellationToken ct)
    {
        if (!ObjectId.TryParse(followerId, out _) || !ObjectId.TryParse(targetId, out _))
            throw new InvalidOperationException("Identificador de usuario inválido.");

        if (followerId == targetId)
            throw new InvalidOperationException("No podés seguirte a vos mismo.");

        await EnsureIndexesAsync(ct);

        var follower = await _users.Find(u => u.Id == followerId && u.IsActive).FirstOrDefaultAsync(ct);
        if (follower == null)
            throw new InvalidOperationException("Tu cuenta no está activa.");

        var target = await _users.Find(u => u.Id == targetId && u.IsActive).FirstOrDefaultAsync(ct);
        if (target == null)
            throw new KeyNotFoundException("Usuario no encontrado.");

        var alreadyFollowing = await _follows
            .Find(f => f.FollowerId == followerId && f.TargetId == targetId)
            .AnyAsync(ct);

        if (!alreadyFollowing)
        {
            var follow = new UserFollow
            {
                FollowerId = followerId,
                TargetId = targetId,
                CreatedAt = DateTime.UtcNow
            };

            var inserted = false;
            try
            {
                await _follows.InsertOneAsync(follow, cancellationToken: ct);
                inserted = true;
            }
            catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                // Idempotente ante doble clic concurrente
            }

            if (inserted)
            {
                var notification = new AppNotification
                {
                    RecipientId = targetId,
                    ActorId = followerId,
                    ActorUsername = follower.Username,
                    ActorAvatarUrl = follower.AvatarUrl,
                    Type = "follow",
                    Message = $"{follower.Username} comenzó a seguirte",
                    ReferenceId = followerId,
                    Read = false,
                    CreatedAt = DateTime.UtcNow
                };

                await _notifications.InsertOneAsync(notification, cancellationToken: ct);

                var dto = MapNotification(notification);
                await _hubContext.Clients.Group(ChatHub.UserGroup(targetId))
                    .SendAsync("NotificationReceived", dto, ct);
                await _hubContext.Clients.Group(ChatHub.UserGroup(targetId))
                    .SendAsync("FollowReceived", new
                    {
                        followerId = follower.Id,
                        followerUsername = follower.Username,
                        followerAvatarUrl = follower.AvatarUrl,
                        createdAt = notification.CreatedAt
                    }, ct);
            }
        }

        // Si el otro usuario ya nos seguía, cualquier solicitud pendiente o rechazada pasa a conversación directa normal
        var targetFollowsFollower = await _follows
            .Find(f => f.FollowerId == targetId && f.TargetId == followerId)
            .AnyAsync(ct);

        await SyncConversationOnFollowChangeAsync(followerId, targetId, targetFollowsFollower, ct);

        return await GetFollowStatusAsync(followerId, targetId, ct);
    }

    public async Task<FollowStatusDto> UnfollowAsync(string followerId, string targetId, CancellationToken ct)
    {
        if (!ObjectId.TryParse(followerId, out _) || !ObjectId.TryParse(targetId, out _))
            throw new InvalidOperationException("Identificador de usuario inválido.");

        await EnsureIndexesAsync(ct);

        await _follows.DeleteOneAsync(f => f.FollowerId == followerId && f.TargetId == targetId, ct);

        await NotifyConversationUpdateIfExistsAsync(followerId, targetId, ct);

        return await GetFollowStatusAsync(followerId, targetId, ct);
    }

    private async Task SyncConversationOnFollowChangeAsync(string userA, string userB, bool mutual, CancellationToken ct)
    {
        var participants = SortParticipants(userA, userB);
        var participantKey = BuildParticipantKey(userA, userB);
        var conv = await _conversations.Find(c => c.ParticipantKey == participantKey || c.ParticipantIds == participants).FirstOrDefaultAsync(ct);
        if (conv == null) return;

        if (mutual && conv.Status != ChatConversationStatus.Direct)
        {
            var update = Builders<ChatConversation>.Update
                .Set(c => c.Status, ChatConversationStatus.Direct)
                .Set(c => c.RejectedBy, null)
                .Set(c => c.UpdatedAt, DateTime.UtcNow);
            await _conversations.UpdateOneAsync(c => c.Id == conv.Id, update, cancellationToken: ct);
        }

        await BroadcastConversationUpdateAsync(conv.Id, userA, userB, ct);
    }

    private async Task NotifyConversationUpdateIfExistsAsync(string userA, string userB, CancellationToken ct)
    {
        var participants = SortParticipants(userA, userB);
        var participantKey = BuildParticipantKey(userA, userB);
        var conv = await _conversations.Find(c => c.ParticipantKey == participantKey || c.ParticipantIds == participants).FirstOrDefaultAsync(ct);
        if (conv != null)
        {
            await BroadcastConversationUpdateAsync(conv.Id, userA, userB, ct);
        }
    }

    private async Task BroadcastConversationUpdateAsync(string conversationId, string userA, string userB, CancellationToken ct)
    {
        var payload = new { conversationId };
        await _hubContext.Clients.Group(ChatHub.UserGroup(userA)).SendAsync("ConversationUpdated", payload, ct);
        await _hubContext.Clients.Group(ChatHub.UserGroup(userB)).SendAsync("ConversationUpdated", payload, ct);
    }

    public async Task<List<PlayerSearchResultDto>> SearchPlayersAsync(
        string currentUserId,
        string? query,
        int limit,
        CancellationToken ct)
    {
        await EnsureIndexesAsync(ct);
        var clampedLimit = Math.Clamp(limit, 1, 30);
        var trimmed = (query ?? string.Empty).Trim();

        var filter = Builders<User>.Filter.And(
            Builders<User>.Filter.Eq(u => u.IsActive, true),
            Builders<User>.Filter.Ne(u => u.Id, currentUserId)
        );

        if (!string.IsNullOrEmpty(trimmed))
        {
            var pattern = new BsonRegularExpression(Regex.Escape(trimmed), "i");
            filter = Builders<User>.Filter.And(
                filter,
                Builders<User>.Filter.Regex(u => u.Username, pattern)
            );
        }

        var users = await _users.Find(filter)
            .SortByDescending(u => u.LastActive)
            .Limit(clampedLimit)
            .ToListAsync(ct);

        if (users.Count == 0)
            return new List<PlayerSearchResultDto>();

        var resultIds = users.Select(u => u.Id).ToList();

        var myFollowingList = ObjectId.TryParse(currentUserId, out _)
            ? await _follows.Find(f => f.FollowerId == currentUserId && resultIds.Contains(f.TargetId)).ToListAsync(ct)
            : new List<UserFollow>();
        var myFollowersList = ObjectId.TryParse(currentUserId, out _)
            ? await _follows.Find(f => f.TargetId == currentUserId && resultIds.Contains(f.FollowerId)).ToListAsync(ct)
            : new List<UserFollow>();

        var followingSet = myFollowingList.Select(f => f.TargetId).ToHashSet();
        var followersSet = myFollowersList.Select(f => f.FollowerId).ToHashSet();

        var allFollowsForTargets = await _follows
            .Find(f => resultIds.Contains(f.TargetId) || resultIds.Contains(f.FollowerId))
            .ToListAsync(ct);

        var followersCountByUser = allFollowsForTargets
            .GroupBy(f => f.TargetId)
            .ToDictionary(g => g.Key, g => g.Count());
        var followingCountByUser = allFollowsForTargets
            .GroupBy(f => f.FollowerId)
            .ToDictionary(g => g.Key, g => g.Count());

        return users.Select(u =>
        {
            var isFollowing = followingSet.Contains(u.Id);
            var followsMe = followersSet.Contains(u.Id);
            return new PlayerSearchResultDto(
                u.Id,
                u.Username,
                u.AvatarUrl,
                u.Games.Select(g => new PlayerGameSummaryDto(g.GameName, g.InGameName, g.Rank)).ToList(),
                followersCountByUser.GetValueOrDefault(u.Id, 0),
                followingCountByUser.GetValueOrDefault(u.Id, 0),
                isFollowing,
                followsMe,
                isFollowing && followsMe
            );
        }).ToList();
    }

    public async Task<List<FollowListItemDto>> GetFollowersAsync(string viewerId, string targetId, CancellationToken ct)
    {
        if (!ObjectId.TryParse(targetId, out _)) return new List<FollowListItemDto>();
        await EnsureIndexesAsync(ct);

        var relations = await _follows.Find(f => f.TargetId == targetId).SortByDescending(f => f.CreatedAt).Limit(100).ToListAsync(ct);
        var ids = relations.Select(r => r.FollowerId).Distinct().ToList();
        return await MapFollowListAsync(viewerId, ids, ct);
    }

    public async Task<List<FollowListItemDto>> GetFollowingAsync(string viewerId, string targetId, CancellationToken ct)
    {
        if (!ObjectId.TryParse(targetId, out _)) return new List<FollowListItemDto>();
        await EnsureIndexesAsync(ct);

        var relations = await _follows.Find(f => f.FollowerId == targetId).SortByDescending(f => f.CreatedAt).Limit(100).ToListAsync(ct);
        var ids = relations.Select(r => r.TargetId).Distinct().ToList();
        return await MapFollowListAsync(viewerId, ids, ct);
    }

    private async Task<List<FollowListItemDto>> MapFollowListAsync(string viewerId, List<string> userIds, CancellationToken ct)
    {
        if (userIds.Count == 0) return new List<FollowListItemDto>();

        var users = await _users.Find(u => userIds.Contains(u.Id) && u.IsActive).ToListAsync(ct);
        var userMap = users.ToDictionary(u => u.Id);

        var viewerFollowing = ObjectId.TryParse(viewerId, out _)
            ? (await _follows.Find(f => f.FollowerId == viewerId && userIds.Contains(f.TargetId)).ToListAsync(ct))
                .Select(f => f.TargetId).ToHashSet()
            : new HashSet<string>();

        var viewerFollowers = ObjectId.TryParse(viewerId, out _)
            ? (await _follows.Find(f => f.TargetId == viewerId && userIds.Contains(f.FollowerId)).ToListAsync(ct))
                .Select(f => f.FollowerId).ToHashSet()
            : new HashSet<string>();

        return userIds
            .Where(userMap.ContainsKey)
            .Select(id =>
            {
                var u = userMap[id];
                return new FollowListItemDto(
                    u.Id,
                    u.Username,
                    u.AvatarUrl,
                    viewerFollowing.Contains(u.Id),
                    viewerFollowers.Contains(u.Id)
                );
            })
            .ToList();
    }

    public async Task<NotificationsPageDto> GetNotificationsAsync(string userId, int limit, CancellationToken ct)
    {
        await EnsureIndexesAsync(ct);
        var items = await _notifications.Find(n => n.RecipientId == userId)
            .SortByDescending(n => n.CreatedAt)
            .Limit(Math.Clamp(limit, 1, 50))
            .ToListAsync(ct);

        var unreadCount = (int)await _notifications.CountDocumentsAsync(
            n => n.RecipientId == userId && !n.Read,
            cancellationToken: ct
        );

        return new NotificationsPageDto(items.Select(MapNotification).ToList(), unreadCount);
    }

    public async Task MarkNotificationReadAsync(string userId, string notificationId, CancellationToken ct)
    {
        if (!ObjectId.TryParse(notificationId, out _)) return;
        await EnsureIndexesAsync(ct);
        await _notifications.UpdateOneAsync(
            n => n.Id == notificationId && n.RecipientId == userId,
            Builders<AppNotification>.Update.Set(n => n.Read, true),
            cancellationToken: ct
        );
    }

    public async Task MarkAllNotificationsReadAsync(string userId, CancellationToken ct)
    {
        await EnsureIndexesAsync(ct);
        await _notifications.UpdateManyAsync(
            n => n.RecipientId == userId && !n.Read,
            Builders<AppNotification>.Update.Set(n => n.Read, true),
            cancellationToken: ct
        );
    }

    public static List<string> SortParticipants(string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? new List<string> { a, b } : new List<string> { b, a };

    public static string BuildParticipantKey(string a, string b)
    {
        var sorted = SortParticipants(a, b);
        return $"{sorted[0]}:{sorted[1]}";
    }

    private static NotificationDto MapNotification(AppNotification n) => new(
        n.Id,
        n.Type,
        n.ActorId,
        n.ActorUsername,
        n.ActorAvatarUrl,
        n.Message,
        n.ReferenceId,
        n.Read,
        n.CreatedAt
    );
}
