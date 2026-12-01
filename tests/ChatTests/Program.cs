using MongoDB.Bson;
using ProyectAPI.DTOs;
using ProyectAPI.Models;
using ProyectAPI.Repositories;
using ProyectAPI.Services;

if (args.Contains("--help"))
{
    Console.WriteLine("ChatTests [--atlas | --atlas-browser | --browser-local]");
    Console.WriteLine("Default: service and loopback HTTP/WebSocket checks without MongoDB.");
    Console.WriteLine("--atlas: opt-in configured MongoDB connection; writes only to an owned chat_validation_<guid> database and drops it in finally.");
    Console.WriteLine("--atlas-browser: run Atlas checks then retain the isolated database until POST /__fixture/stop.");
    Console.WriteLine("--browser-local: loopback browser fixture with in-memory storage only; never loads MongoDB configuration.");
    return;
}

if (args.Contains("--browser-local"))
{
    await BrowserHost.RunLocalAsync();
    return;
}

if (args.Contains("--atlas") || args.Contains("--atlas-browser"))
{
    await AtlasChecks.RunAsync(args.Contains("--atlas-browser"));
    return;
}

var checks = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
async Task Error(string code, Func<Task> action)
{
    try { await action(); throw new Exception("Expected " + code); }
    catch (ChatOperationException e) { Check(e.Code == code, code); }
}
var a = ObjectId.GenerateNewId().ToString();
var b = ObjectId.GenerateNewId().ToString();
var outsider = ObjectId.GenerateNewId().ToString();
var users = new TestUsers(a, b, outsider);
var store = new TestChatRepository();
var clock = new TestClock();
var publisher = new TestPublisher();
var service = new ChatService(store, users, new ChatSendCoordinator(clock), publisher, clock);
var opened = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => service.OpenAsync(i % 2 == 0 ? a : b, i % 2 == 0 ? b : a, default)));
Check(opened.Select(x => x.Id).Distinct().Count() == 1, "concurrent reciprocal open has one pair");
var chat = opened[0].Id;
await Error("invalid_recipient", () => service.OpenAsync(a, a, default));
await Error("user_not_found", () => service.OpenAsync(a, ObjectId.GenerateNewId().ToString(), default));
await Error("invalid_id", () => service.OpenAsync(a, "bad", default));
await Error("chat_not_found", () => service.MessagesAsync(outsider, chat, 30, null, null, default));
await Error("chat_not_found", () => service.SendAsync(outsider, new(chat, Guid.NewGuid().ToString(), "secret"), default));
await Error("invalid_text", () => service.SendAsync(a, new(chat, Guid.NewGuid().ToString(), " \t\n"), default));
await Error("invalid_text", () => service.SendAsync(a, new(chat, Guid.NewGuid().ToString(), new string('x', 2001)), default));
await Error("invalid_client_message_id", () => service.SendAsync(a, new(chat, "bad", "hello"), default));
Check(store.Messages.Count == 0, "invalid commands persist nothing");
var key = Guid.NewGuid().ToString();
var repeated = await Task.WhenAll(Enumerable.Range(0, 15).Select(_ => service.SendAsync(a, new(chat, key, " <b>hello</b> "), default)));
Check(repeated.Select(x => x.Id).Distinct().Count() == 1 && store.Messages.Count == 1, "concurrent retries persist once");
Check(publisher.Messages.Count == 1 && publisher.Messages[0].Users.SequenceEqual(new[] { a, b }.Order()), "one event goes only to participants");
Check(repeated[0].Text == " <b>hello</b> ", "text preserved without HTML processing");
await Error("idempotency_conflict", () => service.SendAsync(a, new(chat, key, "changed"), default));
var own = await service.ListAsync(a, 30, null, default);
var inbox = await service.ListAsync(b, 30, null, default);
Check(own.TotalUnreadCount == 0 && inbox.TotalUnreadCount == 1, "only received messages are unread");
await Error("chat_not_found", () => service.ReadAsync(outsider, chat, repeated[0].Id, default));
await Error("message_not_found", () => service.ReadAsync(b, chat, ObjectId.GenerateNewId().ToString(), default));
for (var i = 0; i < 19; i++) await service.SendAsync(a, new(chat, Guid.NewGuid().ToString(), "message " + i), default);
await Error("rate_limited", () => service.SendAsync(a, new(chat, Guid.NewGuid().ToString(), "excess"), default));
Check((await service.SendAsync(a, new(chat, key, " <b>hello</b> "), default)).Id == repeated[0].Id, "idempotent retry works at rate limit");
var latest = await service.MessagesAsync(b, chat, 7, null, null, default);
var older = await service.MessagesAsync(b, chat, 7, latest.OldestCursor, null, default);
Check(latest.Items.Count == 7 && older.Items.Count == 7 && !latest.Items.Select(x => x.Id).Intersect(older.Items.Select(x => x.Id)).Any(), "same timestamp backward pagination has no overlap");
var drained = await service.MessagesAsync(b, chat, 7, null, older.NewestCursor, default);
Check(drained.Items.Select(x => x.Id).SequenceEqual(latest.Items.Select(x => x.Id)), "after returns earliest newer messages for draining");
await Error("invalid_cursor", () => service.MessagesAsync(b, chat, 30, "broken", null, default));
await Error("invalid_cursor", () => service.MessagesAsync(b, chat, 30, latest.OldestCursor, latest.NewestCursor, default));
await Error("invalid_page_size", () => service.MessagesAsync(b, chat, 101, null, null, default));
var last = latest.Items[^1];
await Task.WhenAll(service.ReadAsync(b, chat, last.Id, default), service.ReadAsync(b, chat, repeated[0].Id, default));
var read = await service.ReadAsync(b, chat, repeated[0].Id, default);
Check(read.LastReadMessageId == last.Id && read.UnreadCount == 0, "concurrent late read cannot regress equal timestamp tuple");
Check(publisher.Reads.All(x => x.User == b), "read state sent only to reader sessions");
clock.Now += TimeSpan.FromSeconds(11);
publisher.Fail = true;
var saved = await service.SendAsync(a, new(chat, Guid.NewGuid().ToString(), "recoverable"), default);
Check((await service.MessagesAsync(b, chat, 30, null, latest.NewestCursor, default)).Items.Single().Id == saved.Id, "publication failure preserves HTTP recovery");
Check((await service.ListAsync(b, 30, null, default)).TotalUnreadCount == 1, "messages after marker remain unread");
var rebuilt = new ChatService(store, users, new ChatSendCoordinator(clock), publisher, clock);
Check((await rebuilt.ListAsync(b, 30, null, default)).TotalUnreadCount == 1, "new service reconstructs persisted unread state");
Console.WriteLine($"{checks} chat checks passed without database or network access.");
await ChatOrderingChecks.RunAsync();
var hubChecks = await HubChecks.RunAsync();
Console.WriteLine($"{hubChecks} real HTTP/WebSocket checks passed on a disposable loopback server.");
