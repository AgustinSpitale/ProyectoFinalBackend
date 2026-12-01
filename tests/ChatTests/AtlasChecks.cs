using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using ProyectAPI.Infrastructure;
using ProyectAPI.Models;
using ProyectAPI.Repositories;
using ProyectAPI.Services;

// Explicit opt-in only: all operations use an owned disposable database.
static class AtlasChecks
{
    public static async Task RunAsync(bool browser)
    {
        AtlasDatabase? fixture = null;
        try
        {
            fixture = AtlasDatabase.Create();
            await fixture.Context.PingAsync(new CancellationTokenSource(TimeSpan.FromSeconds(45)).Token);
            Console.WriteLine("ATLAS_DATABASE " + fixture.Name);
            await fixture.SeedAsync();
            await CheckAsync(fixture);
            if (browser) await BrowserHost.RunAsync(fixture);
        }
        catch (Exception error)
        {
            // Driver errors may contain host names or credentials; never print their messages.
            Console.Error.WriteLine("ATLAS_VALIDATION_FAILED " + SafeError(error));
            Environment.ExitCode = 1;
        }
        finally
        {
            if (fixture is not null && !fixture.WriteStarted) Console.WriteLine("ATLAS_DATABASE_NOT_CREATED " + fixture.Name);
            if (fixture?.WriteStarted == true)
            {
                try { await fixture.DropAsync(); Console.WriteLine("ATLAS_DATABASE_DELETED " + fixture.Name); }
                catch (Exception error) { Console.Error.WriteLine("ATLAS_CLEANUP_FAILED " + fixture.Name + " " + SafeError(error)); Environment.ExitCode = 1; }
            }
        }
    }

    private static string SafeError(Exception error) => error switch
    {
        AtlasAssertionException => "assertion " + error.Message,
        MongoCommandException command => $"MongoCommandException code={command.Code} name={command.CodeName}",
        _ => error.GetType().Name
    };

    private static async Task CheckAsync(AtlasDatabase fixture)
    {
        var checks = 0;
        void Check(bool result, string name) { if (!result) throw new AtlasAssertionException(name); checks++; Console.WriteLine("PASS ATLAS " + name); }
        var context = fixture.Context;
        var db = context.Database;
        var repository = new ChatRepository(context);
        var users = new UserRepository(context);
        var clock = new TestClock();
        using var coordinator = new ChatSendCoordinator(clock);
        ChatService Service(IChatRepository repo, ChatSendCoordinator sends) => new(repo, users, sends, new TestPublisher(), clock);
        var service = Service(repository, coordinator);
        var a = fixture.A.Id; var b = fixture.B.Id; var outsider = fixture.Admin.Id;
        var opened = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => service.OpenAsync(i % 2 == 0 ? a : b, i % 2 == 0 ? b : a, default)));
        var chat = opened[0].Id;
        Check(opened.All(x => x.Id == chat) && await db.GetCollection<ChatConversation>("ChatConversations").CountDocumentsAsync(FilterDefinition<ChatConversation>.Empty) == 1, "reciprocal concurrent opens persist one pair");
        var conversationIndexes = await (await db.GetCollection<BsonDocument>("ChatConversations").Indexes.ListAsync()).ToListAsync();
        var messageIndexes = await (await db.GetCollection<BsonDocument>("ChatMessages").Indexes.ListAsync()).ToListAsync();
        Check(conversationIndexes.Any(x => x["key"].AsBsonDocument.Contains("ParticipantKey") && x.GetValue("unique", false).AsBoolean), "participant pair unique index exists");
        Check(conversationIndexes.Any(x => x["key"].AsBsonDocument.ElementCount == 3 && x["key"]["ParticipantIds"] == 1 && x["key"]["CreatedAt"] == -1 && x["key"]["_id"] == -1), "conversation page index exists");
        Check(messageIndexes.Any(x => x["key"].AsBsonDocument.ElementCount == 3 && x["key"].AsBsonDocument.Contains("ClientMessageId") && x.GetValue("unique", false).AsBoolean), "send idempotency unique index exists");
        Check(messageIndexes.Any(x => x["key"].AsBsonDocument.Contains("ConversationId") && x["key"].AsBsonDocument.Contains("CreatedAt") && x["key"]["_id"] == 1), "message tuple index exists");
        var key = Guid.NewGuid().ToString();
        var retry = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => service.SendAsync(a, new(chat, key, "literal <b>Atlas</b>"), default)));
        var repositoryRetries = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => repository.InsertAsync(new ChatMessage
        {
            ConversationId = chat, SenderId = a, ClientMessageId = key, Text = "literal <b>Atlas</b>", CreatedAt = clock.Now.UtcDateTime
        }, default)));
        Check(repositoryRetries.All(x => !x.Created && x.Message.Id == retry[0].Id), "repository retries use real unique index without in-process coordination");
        Check(retry.All(x => x.Id == retry[0].Id) && await db.GetCollection<ChatMessage>("ChatMessages").CountDocumentsAsync(FilterDefinition<ChatMessage>.Empty) == 1, "concurrent retries persist exactly once");
        async Task<string> Snapshot()
        {
            var values = new List<string>();
            foreach (var collection in new[] { "ChatConversations", "ChatMessages", "ChatReadMarkers" })
                values.Add((await db.GetCollection<BsonDocument>(collection).Find(FilterDefinition<BsonDocument>.Empty).Sort(Builders<BsonDocument>.Sort.Ascending("_id")).ToListAsync()).ToJson());
            return string.Join("\n", values);
        }
        async Task Reject(string code, Func<Task> action)
        {
            var before = await Snapshot();
            try { await action(); throw new AtlasAssertionException("expected " + code); }
            catch (ChatOperationException error) { Check(error.Code == code && before == await Snapshot(), code + " rejects without persisted mutation"); }
        }
        await Reject("idempotency_conflict", () => service.SendAsync(a, new(chat, key, "different"), default));
        await Reject("chat_not_found", () => service.MessagesAsync(outsider, chat, 20, null, null, default));
        await Reject("chat_not_found", () => service.SendAsync(outsider, new(chat, Guid.NewGuid().ToString(), "forbidden"), default));
        await Reject("chat_not_found", () => service.ReadAsync(outsider, chat, retry[0].Id, default));
        await Reject("invalid_text", () => service.SendAsync(a, new(chat, Guid.NewGuid().ToString(), "  "), default));
        for (var i = 0; i < 8; i++) await service.SendAsync(a, new(chat, Guid.NewGuid().ToString(), "same time " + i), default);
        var all = await service.MessagesAsync(b, chat, 100, null, null, default);
        Check(all.Items.Select(x => x.CreatedAt).Distinct().Count() == 1, "fixture exercises equal timestamp tuples");
        var ids = new List<string>(); string? beforeCursor = null;
        do { var page = await service.MessagesAsync(b, chat, 3, beforeCursor, null, default); ids.AddRange(page.Items.Select(x => x.Id)); beforeCursor = page.HasMore ? page.OldestCursor : null; } while (beforeCursor is not null);
        Check(ids.Count == 9 && ids.Distinct().Count() == 9 && ids.Order().SequenceEqual(all.Items.Select(x => x.Id).Order()), "backward pages have no loss or overlap at equal time");
        var after = await service.MessagesAsync(b, chat, 3, null, new ChatCursor(all.Items[0].CreatedAt, all.Items[0].Id).Encode(), default);
        Check(after.Items.Select(x => x.Id).SequenceEqual(all.Items.Skip(1).Take(3).Select(x => x.Id)), "forward page drains earliest newer tuple");
        await Task.WhenAll(all.Items.Reverse().Select(x => service.ReadAsync(b, chat, x.Id, default)));
        var marker = await repository.MarkerAsync(chat, b, default);
        Check(marker?.LastReadMessageId == all.Items[^1].Id && await repository.UnreadAsync(chat, b, marker, default) == 0, "concurrent read markers retain maximum tuple");
        using var restartedCoordinator = new ChatSendCoordinator(clock);
        var restarted = Service(new ChatRepository(context), restartedCoordinator);
        Check((await restarted.MessagesAsync(b, chat, 100, null, null, default)).Items.Select(x => x.Id).SequenceEqual(all.Items.Select(x => x.Id)) && (await restarted.ListAsync(b, 30, null, default)).TotalUnreadCount == 0, "repository and service reconstruction retain history and read state");
        // Persist a high tuple directly, then reconstruct the service with a rolled-back clock.
        var high = new ChatMessage { Id = "ffffffffffffffffffffffff", ConversationId = chat, SenderId = a, ClientMessageId = Guid.NewGuid().ToString(), Text = "persisted high tuple", CreatedAt = clock.Now.UtcDateTime.AddSeconds(5) };
        await repository.InsertAsync(high, default);
        var sent = await restarted.SendAsync(a, new(chat, Guid.NewGuid().ToString(), "after reconstruction"), default);
        Check(ChatCursor.Compare(sent.CreatedAt, sent.Id, new(high.CreatedAt, high.Id)) > 0, "restart and clock rollback append above actual persisted maximum");
        Check((await restarted.MessagesAsync(b, chat, 20, null, new ChatCursor(high.CreatedAt, high.Id).Encode(), default)).Items.Single().Id == sent.Id && (await restarted.ListAsync(b, 30, null, default)).TotalUnreadCount == 2, "recovery and unread include messages after reconstructed marker");
        fixture.ConversationId = chat;
        Console.WriteLine($"{checks} real Atlas checks passed.");
    }
}

sealed class AtlasAssertionException(string check) : Exception(check);

sealed class AtlasDatabase
{
    public string Name { get; }
    public bool WriteStarted { get; private set; }
    private string ConfiguredName { get; }
    public MongoDbContext Context { get; }
    public User A { get; } = new() { Id = ObjectId.GenerateNewId().ToString(), Username = "AtlasJugadorA", Email = "a@fixture.invalid" };
    public User B { get; } = new() { Id = ObjectId.GenerateNewId().ToString(), Username = "AtlasJugadorB", Email = "b@fixture.invalid" };
    public User Admin { get; } = new() { Id = ObjectId.GenerateNewId().ToString(), Username = "AtlasAdminAjeno", Email = "admin@fixture.invalid", Role = "Admin" };
    public string ConversationId { get; set; } = "";
    private AtlasDatabase(MongoDbSettings settings, string configuredName)
    { Name = settings.DatabaseName; ConfiguredName = configuredName; Context = new(Options.Create(settings)); Validate(); }
    public static AtlasDatabase Create()
    {
        var directory = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ProyectAPI.csproj")))
        {
            var nested = Path.Combine(directory.FullName, "Backend", "ProyectAPI");
            if (File.Exists(Path.Combine(nested, "ProyectAPI.csproj"))) { directory = new(nested); break; }
            directory = directory.Parent;
        }
        if (directory is null) throw new InvalidOperationException("Backend configuration root not found.");
        var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? "Development";
        var configuration = new ConfigurationBuilder().SetBasePath(directory.FullName)
            .AddJsonFile("appsettings.json", optional: true).AddJsonFile($"appsettings.{environment}.json", optional: true)
            .AddUserSecrets(typeof(ProyectAPI.Controllers.ChatController).Assembly, optional: true).AddEnvironmentVariables().Build();
        var settings = configuration.GetSection(MongoDbSettings.SectionName).Get<MongoDbSettings>() ?? throw new InvalidOperationException("Mongo configuration unavailable.");
        if (string.IsNullOrWhiteSpace(settings.ConnectionString) || string.IsNullOrWhiteSpace(settings.DatabaseName)) throw new InvalidOperationException("Mongo configuration incomplete.");
        var configuredName = settings.DatabaseName;
        settings.DatabaseName = "chat_validation_" + Guid.NewGuid().ToString("N");
        return new(settings, configuredName);
    }
    private void Validate()
    {
        if (!Name.StartsWith("chat_validation_", StringComparison.Ordinal) || Name.Length != 48 || !Guid.TryParseExact(Name[16..], "N", out _) || Name == ConfiguredName || Context.Database.DatabaseNamespace.DatabaseName != Name)
            throw new InvalidOperationException("Disposable database ownership validation failed.");
    }
    public Task SeedAsync() { Validate(); WriteStarted = true; return Context.Database.GetCollection<User>("users").InsertManyAsync([A, B, Admin]); }
    public Task DropAsync() { Validate(); return Context.Database.Client.DropDatabaseAsync(Name, new CancellationTokenSource(TimeSpan.FromSeconds(45)).Token); }
}
