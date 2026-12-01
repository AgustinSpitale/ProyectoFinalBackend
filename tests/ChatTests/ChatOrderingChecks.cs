using MongoDB.Bson;
using ProyectAPI.Services;

static class ChatOrderingChecks
{
    public static async Task RunAsync()
    {
        var clock = new TestClock();
        using var coordinator = new ChatSendCoordinator(clock);
        var a = ObjectId.GenerateNewId().ToString();
        var b = ObjectId.GenerateNewId().ToString();
        while (ReferenceEquals(coordinator.Gate(a), coordinator.Gate(b))) b = ObjectId.GenerateNewId().ToString();
        var store = new TestChatRepository();
        var publisher = new TestPublisher { Fail = true };
        var service = new ChatService(store, new TestUsers(a, b), coordinator, publisher, clock);
        var chat = (await service.OpenAsync(a, b, default)).Id;
        var initial = await service.SendAsync(a, new(chat, Guid.NewGuid().ToString(), "initial"), default);
        await service.ReadAsync(b, chat, initial.Id, default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeInsert = async message =>
        {
            if (message.Text != "delayed-commit") return;
            entered.TrySetResult();
            await release.Task;
        };
        var delayedSend = service.SendAsync(a, new(chat, Guid.NewGuid().ToString(), "delayed-commit"), default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Now += TimeSpan.FromSeconds(1);
        var ownSend = service.SendAsync(b, new(chat, Guid.NewGuid().ToString(), "newer-own"), default);
        var recoveryCursor = new ChatCursor(initial.CreatedAt, initial.Id).Encode();
        await Task.WhenAny(ownSend, Task.Delay(150));
        try
        {
            // Before the fix, B can display and mark its own newer message while A has not committed.
            if (ownSend.IsCompleted)
            {
                var own = await ownSend;
                await service.ReadAsync(b, chat, own.Id, default);
                recoveryCursor = new ChatCursor(own.CreatedAt, own.Id).Encode();
            }
        }
        finally { release.TrySetResult(); }
        var delayed = await delayedSend.WaitAsync(TimeSpan.FromSeconds(2));
        await ownSend.WaitAsync(TimeSpan.FromSeconds(2));
        var recovered = await service.MessagesAsync(b, chat, 30, null, recoveryCursor, default);
        var unread = (await service.ListAsync(b, 30, null, default)).TotalUnreadCount;
        if (unread != 1 || !recovered.Items.Any(x => x.Id == delayed.Id))
            throw new Exception($"Delayed commit must remain unread and recoverable after displayed cursor: unread={unread}, recovered={recovered.Items.Count}");
        Console.WriteLine("PASS delayed cross-sender commit cannot disappear behind read/recovery cursor after failed publication");

        // A prior process can have generated a larger ObjectId in the same millisecond.
        var seed = new ProyectAPI.Models.ChatMessage
        {
            Id = "ffffffffffffffffffffffff", ConversationId = chat, SenderId = a,
            ClientMessageId = Guid.NewGuid().ToString(), Text = "prior-process", CreatedAt = clock.Now.UtcDateTime
        };
        await store.InsertAsync(seed, default);
        await service.ReadAsync(b, chat, seed.Id, default);
        var sameMillisecond = await service.SendAsync(a, new(chat, Guid.NewGuid().ToString(), "same-ms"), default);
        if (ChatCursor.Compare(sameMillisecond.CreatedAt, sameMillisecond.Id, new(seed.CreatedAt, seed.Id)) <= 0)
            throw new Exception("Same-ms new ObjectId must advance beyond larger prior-process ID");
        Console.WriteLine("PASS same millisecond with lower ObjectId advances cursor tuple");
        await service.ReadAsync(b, chat, sameMillisecond.Id, default);
        clock.Now -= TimeSpan.FromHours(1);
        using var restartedCoordinator = new ChatSendCoordinator(clock);
        var restarted = new ChatService(store, new TestUsers(a, b), restartedCoordinator, publisher, clock);
        var rollback = await restarted.SendAsync(a, new(chat, Guid.NewGuid().ToString(), "clock-rollback"), default);
        var rollbackRecovery = await restarted.MessagesAsync(b, chat, 30, null, new ChatCursor(sameMillisecond.CreatedAt, sameMillisecond.Id).Encode(), default);
        if ((await restarted.ListAsync(b, 30, null, default)).TotalUnreadCount != 1 || rollbackRecovery.Items.Single().Id != rollback.Id)
            throw new Exception("Clock rollback across coordinator restart must preserve unread and cursor recovery");
        Console.WriteLine("PASS clock rollback after coordinator restart preserves unread and recovery");
    }
}
