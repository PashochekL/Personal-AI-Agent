using System.Net;
using AiAgent.Api;
using AiAgent.Shared;
using AiAgent.Tools.Reminders;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using ReminderTesting;

static class IntegrationChecks
{
    public static async Task<int> RunAsync(string database)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2)); var ct = deadline.Token;
        var count = await MigrationChecks.RunAsync(database);
        void Check(bool value, string name) { if (!value) throw new Exception("FAIL: " + name); count++; Console.WriteLine("PASS: " + name); }
        async Task Reject(Func<Task> action, string name)
        {
            try { await action(); throw new Exception("Expected reminder rejection"); }
            catch (ReminderException) { Check(true, name); }
        }
        var clock = new ManualClock(DateTimeOffset.Parse("2027-01-01T10:00Z"));
        var options = new BackendOptions { Database = database, Redis = "unused", ApiKey = new string('s', 32),
            Scope = new MemoryScope { OwnerId = "reminder-test-" + Guid.NewGuid().ToString("N"), ProjectId = "synthetic" }, Clock = clock };
        await using var db = NpgsqlDataSource.Create(database);
        var tasks = new PostgresTaskStore(db, options); await tasks.InitializeAsync(ct);
        using var stub = new ReminderTelegramStub();
        using var delivery = new TelegramReminderDelivery(ReminderTelegramStub.Token, stub);
        var store = new PostgresReminderStore(db, options, clock, delivery); await store.InitializeAsync(ct);
        var session = await tasks.CreateSessionAsync(ct);
        var lease = Guid.NewGuid().ToString("N");
        Task<Reminder> Create(string text = "synthetic", string repeat = "none", int seconds = 60) => store.CreateAsync(text,
            new(clock.GetUtcNow().AddSeconds(seconds).DateTime, "UTC", repeat), clock.GetUtcNow().AddSeconds(seconds), ct);
        async Task<Reminder> Get(string id) => (await store.ListAsync(true, null, ct)).Items.Single(r => r.Id == id);
        async Task<int> Scalar(string sql, string id)
        {
            await using var command = db.CreateCommand(sql); command.Parameters.AddWithValue(id);
            return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
        }
        async Task Tick()
        {
            while (await store.ClaimAsync(ct) is { } claim) await store.DeliverAsync(claim, ct);
        }
        try
        {
            await Reject(() => Create(), "unlinked Telegram rejected with setup instructions");
            var link = await tasks.CreateTelegramLinkAsync(new(session.SessionId, ReminderTelegramStub.Bot, lease), ct);
            await tasks.ConnectTelegramAsync(ReminderTelegramStub.Bot, lease, new(link, ReminderTelegramStub.Owner), ct);
            await tasks.ReturnToConsoleAsync(session.SessionId, ct);
            using (var noToken = new TelegramReminderDelivery(null))
            {
                var disabled = new PostgresReminderStore(db, options, clock, noToken);
                await Reject(() => disabled.CreateAsync("synthetic", new(clock.GetUtcNow().AddMinutes(1).DateTime, "UTC", "none"), clock.GetUtcNow().AddMinutes(1), ct), "binding alone cannot promise delivery without configured token");
            }
            var reminder = await Create();
            Check((await store.ListAsync(false, null, ct)).Items.Single().Id == reminder.Id, "PostgreSQL create and active list");
            reminder = await store.UpdateAsync(reminder.Id, "edited", new(clock.GetUtcNow().AddMinutes(2).DateTime, "UTC", "none"), clock.GetUtcNow().AddMinutes(2), ct);
            Check(reminder.Text == "edited" && reminder.NextAt == clock.GetUtcNow().AddMinutes(2), "atomic time and text update");
            foreach (var other in new[]
            {
                new MemoryScope { OwnerId = options.Scope.OwnerId + "other", ProjectId = options.Scope.ProjectId },
                new MemoryScope { OwnerId = options.Scope.OwnerId, ProjectId = "other-project" }
            })
            {
                var foreign = new PostgresReminderStore(db, new BackendOptions { Database = database, Redis = "unused", ApiKey = options.ApiKey, Scope = other }, clock, delivery);
                Check((await foreign.ListAsync(true, null, ct)).Items.Count == 0, "owner/project list isolation");
                await Reject(() => foreign.CancelAsync(reminder.Id, ct), "owner/project cancel isolation");
                await Reject(() => foreign.UpdateAsync(reminder.Id, "foreign", null, null, ct), "owner/project update isolation");
                Check(await foreign.ClaimAsync(ct) is null, "owner/project worker isolation");
            }
            await store.CancelAsync(reminder.Id, ct); await store.CancelAsync(reminder.Id, ct);
            clock.Advance(TimeSpan.FromMinutes(3)); await Tick();
            Check(stub.Attempts == 0 && (await Get(reminder.Id)).Status == "cancelled", "cancel before due is idempotent and prevents delivery");
            await Reject(() => store.UpdateAsync(reminder.Id, "resurrect", null, null, ct), "cancelled reminder cannot be silently reactivated");

            var race = await Create(); clock.Advance(TimeSpan.FromMinutes(1));
            var claimed = (await store.ClaimAsync(ct))!;
            await store.CancelAsync(race.Id, ct);
            Check(!await store.DeliverAsync(claimed, ct) && stub.Attempts == 0, "cancel immediately before sending fences already claimed work");

            var edited = await Create("stale"); clock.Advance(TimeSpan.FromMinutes(1));
            var oldClaim = (await store.ClaimAsync(ct))!;
            await store.UpdateAsync(edited.Id, "new snapshot", new(clock.GetUtcNow().AddMinutes(1).DateTime, "UTC", "none"), clock.GetUtcNow().AddMinutes(1), ct);
            Check(!await store.DeliverAsync(oldClaim, ct), "update invalidates an in-flight claim before network I/O");
            clock.Advance(TimeSpan.FromMinutes(1));
            var workers = Enumerable.Range(0, 8).Select(async _ =>
            {
                var workerStore = new PostgresReminderStore(db, options, clock, delivery);
                if (await workerStore.ClaimAsync(ct) is { } claim) await workerStore.DeliverAsync(claim, ct);
            });
            await Task.WhenAll(workers);
            Check(stub.Messages.Count == 1 && stub.Messages.Single().Text == "🔔 Напоминание: new snapshot" && stub.Messages.Single().Recipient == ReminderTelegramStub.Owner,
                "eight concurrent workers send once to trusted binding while dialogue is in CLI");
            await Tick();
            Check(stub.Attempts == 1 && (await Get(edited.Id)).Status == "completed", "completed occurrence cannot be claimed again");
            await Reject(() => store.CancelAsync(edited.Id, ct), "cancel reports already delivered instead of claiming recall");

            var restored = await Create("restart");
            clock.Advance(TimeSpan.FromDays(2));
            await using (var restartedDb = NpgsqlDataSource.Create(database))
            {
                var restarted = new PostgresReminderStore(restartedDb, options, clock, delivery);
                await restarted.InitializeAsync(ct);
                Check((await restarted.ListAsync(false, null, ct)).Items.Any(r => r.Id == restored.Id), "schedule survives new connections and service reconstruction");
                // A background service delivers with no agent run or incoming user message.
                using var background = new ReminderWorker(restarted, NullLogger<ReminderWorker>.Instance, TimeProvider.System);
                await background.StartAsync(ct);
                while ((await Get(restored.Id)).Status == "active") await Task.Delay(10, ct);
                await background.StopAsync(ct);
            }
            Check(stub.Messages.Count == 2 && (await Get(restored.Id)).LastResult == "sent", "overdue one-time reminder delivered by independent background service after restart");

            var rateLimited = await Create("rate limit"); clock.Advance(TimeSpan.FromMinutes(1));
            stub.Error = HttpStatusCode.TooManyRequests; stub.RetryAfter = 600;
            await Tick(); var attempts = stub.Attempts;
            Check((await Get(rateLimited.Id)).Status == "active" && (await Get(rateLimited.Id)).LastResult == "telegram_retry", "failed send stays durable and exposes delivery result");
            clock.Advance(TimeSpan.FromSeconds(599)); await Tick();
            Check(stub.Attempts == attempts, "Telegram retry_after longer than five minutes is respected");
            stub.Error = null; clock.Advance(TimeSpan.FromSeconds(1)); await Tick();
            Check((await Get(rateLimited.Id)).Status == "completed" && await Scalar("SELECT attempts FROM damir_reminder_deliveries WHERE reminder_id=$1 AND status='sent'", rateLimited.Id) == 2,
                "successful retry records two attempts and one confirmed delivery");

            var unknown = await Create("uncertain"); clock.Advance(TimeSpan.FromMinutes(1));
            stub.LoseReceipt = true; await Tick();
            Check((await Get(unknown.Id)).LastResult == "delivery_unknown", "lost Telegram receipt is recorded as uncertain");
            clock.Advance(TimeSpan.FromSeconds(5)); await Tick();
            Check(stub.Messages.Count(m => m.Text.EndsWith("uncertain")) == 2 && (await Get(unknown.Id)).Status == "completed", "uncertain network result can duplicate; retry is explicit and bounded");

            var permanent = await Create("blocked bot"); clock.Advance(TimeSpan.FromMinutes(1));
            stub.Error = HttpStatusCode.Forbidden; await Tick(); stub.Error = null;
            Check((await Get(permanent.Id)).Status == "failed" && (await store.ListAsync(false, null, ct)).Items.Any(r => r.Id == permanent.Id), "permanent Telegram rejection remains visible for user action");
            await store.UpdateAsync(permanent.Id, null, new(clock.GetUtcNow().AddMinutes(1).DateTime, "UTC", "none"), clock.GetUtcNow().AddMinutes(1), ct);
            clock.Advance(TimeSpan.FromMinutes(1)); await Tick();
            Check((await Get(permanent.Id)).Status == "completed", "failed reminder resumes only with an explicit future schedule");

            var retryLimit = await Create("transient failures"); clock.Advance(TimeSpan.FromMinutes(1));
            stub.Error = HttpStatusCode.ServiceUnavailable; stub.RetryAfter = 1;
            for (var i = 0; i < PostgresReminderStore.MaxAttempts; i++) { await Tick(); clock.Advance(TimeSpan.FromHours(1)); }
            stub.Error = null; var exhaustedAttempts = stub.Attempts; await Tick();
            Check((await Get(retryLimit.Id)).Status == "failed" && stub.Attempts == exhaustedAttempts &&
                await Scalar("SELECT attempts FROM damir_reminder_deliveries WHERE reminder_id=$1", retryLimit.Id) == PostgresReminderStore.MaxAttempts,
                "transient retry budget is bounded and persisted");

            var crash = await Create("crash before sending"); clock.Advance(TimeSpan.FromMinutes(1));
            var abandoned = (await store.ClaimAsync(ct))!;
            Check(await store.ClaimAsync(ct) is null, "unexpired claim excludes other workers");
            clock.Advance(PostgresReminderStore.ClaimDuration);
            var replacement = (await store.ClaimAsync(ct))!;
            Check(!await store.DeliverAsync(abandoned, ct) && await store.DeliverAsync(replacement, ct), "expired claim is recovered and stale worker is fenced");
            Check(await Scalar("SELECT attempts FROM damir_reminder_deliveries WHERE reminder_id=$1", crash.Id) == 2, "crash does not reset attempt count");

            var crashes = await Create("repeated crash"); clock.Advance(TimeSpan.FromMinutes(1));
            for (var i = 0; i < PostgresReminderStore.MaxAttempts; i++) { Check(await store.ClaimAsync(ct) is not null, "crash attempt persisted"); clock.Advance(PostgresReminderStore.ClaimDuration); }
            Check(await store.ClaimAsync(ct) is null && (await Get(crashes.Id)).Status == "failed", "repeated crashes exhaust retry budget without endless send attempts");

            var recurring = await Create("daily", "daily");
            var original = recurring.NextAt!.Value;
            clock.Advance(TimeSpan.FromDays(10)); await Tick();
            Check(stub.Messages.Count(m => m.Text.EndsWith(": daily")) == 1 && (await Get(recurring.Id)).NextAt == original.AddDays(10), "overdue recurring reminders coalesce into one delivery and resume future schedule");
            clock.Advance(TimeSpan.FromMinutes(1));
            var sendClaim = (await store.ClaimAsync(ct))!;
            stub.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously); stub.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var sending = store.DeliverAsync(sendClaim, ct); await stub.Entered.Task.WaitAsync(ct);
            var cancelling = store.CancelAsync(recurring.Id, ct);
            await Task.Delay(50, ct);
            Check(!cancelling.IsCompleted, "cancel serializes with already-started HTTP send");
            Check(!await store.DeliverAsync(sendClaim, ct), "concurrent dispatcher cannot send even with the same claim token");
            stub.Release.SetResult(); await sending; await cancelling; stub.Entered = null; stub.Release = null;
            var sentCount = stub.Messages.Count; clock.Advance(TimeSpan.FromDays(2)); await Tick();
            Check(stub.Messages.Count == sentCount && (await Get(recurring.Id)).Status == "cancelled", "cancel after in-flight send prevents all future recurrences");

            var intervalStart = clock.GetUtcNow().AddMinutes(1);
            var intervalSchedule = new ReminderSchedule(intervalStart.DateTime, "UTC", "interval", IntervalSeconds: 300);
            var interval = await store.CreateAsync("interval snooze", intervalSchedule, intervalStart, ct);
            clock.Advance(TimeSpan.FromMinutes(1));
            var staleSnoozeClaim = (await store.ClaimAsync(ct))!;
            var snoozed = await store.SnoozeAsync(interval.Id, 120, ct);
            Check(snoozed.NextAt == intervalStart.AddMinutes(2) && snoozed.Schedule == intervalSchedule, "snooze persists new next time without changing original interval anchor");
            Check(!await store.DeliverAsync(staleSnoozeClaim, ct), "snooze fences claimed old notification before send");
            await store.InitializeAsync(ct);
            Check((await Get(interval.Id)).Schedule.IntervalSeconds == 300 && (await Get(interval.Id)).NextAt == snoozed.NextAt, "interval and snooze survive reinitialization");
            clock.Advance(TimeSpan.FromMinutes(2)); await Tick();
            Check((await Get(interval.Id)).NextAt == intervalStart.AddMinutes(5), "snooze delivery resumes original interval rhythm");
            clock.Advance(TimeSpan.FromHours(2)); await Tick();
            Check(stub.Messages.Count(m => m.Text.EndsWith(": interval snooze")) == 2 && (await Get(interval.Id)).NextAt == intervalStart.AddMinutes(125), "interval downtime produces one coalesced notification and future anchored occurrence");
            await store.CancelAsync(interval.Id, ct);
            await Reject(() => store.SnoozeAsync(interval.Id, 60, ct), "snooze cannot reactivate cancelled reminder");
            await Reject(() => store.SnoozeAsync(edited.Id, 60, ct), "snooze cannot reactivate delivered one-time reminder");

            var weekdayLocal = clock.GetUtcNow().AddDays(1).Date.AddHours(10);
            while (weekdayLocal.DayOfWeek != DayOfWeek.Friday) weekdayLocal = weekdayLocal.AddDays(1);
            var weekdaySchedule = new ReminderSchedule(weekdayLocal, "UTC", "weekdays");
            var weekday = await store.CreateAsync("weekday", weekdaySchedule, weekdaySchedule.First(), ct);
            clock.Advance(weekdaySchedule.First() - clock.GetUtcNow()); await Tick();
            Check((await Get(weekday.Id)).NextAt == weekdaySchedule.First().AddDays(3), "persisted Friday weekday delivery resumes on Monday");
            await store.CancelAsync(weekday.Id, ct);

            var futureGap = new ReminderSchedule(ReminderSchedule.ParseLocal("2027-03-13T02:30"), "America/New_York", "daily");
            var dst = await store.CreateAsync("DST attention", futureGap, futureGap.First(), ct);
            clock.Advance(futureGap.First() - clock.GetUtcNow()); await Tick();
            Check((await Get(dst.Id)).Status == "needs_attention" && (await Get(dst.Id)).LastResult == "sent_schedule_needs_attention", "future DST gap pauses persisted schedule after confirming current delivery");

            for (var i = 0; i < 24; i++) await Create("page " + i);
            var first = await store.ListAsync(false, null, ct);
            var second = await store.ListAsync(false, first.NextAfterId, ct);
            Check(first.Items.Count == 20 && first.NextAfterId is not null && second.Items.Count > 0 && !first.Items.Select(r => r.Id).Intersect(second.Items.Select(r => r.Id)).Any(), "scoped pagination makes every active reminder reachable");
        }
        finally
        {
            foreach (var sql in new[]
            {
                "DELETE FROM damir_reminder_deliveries WHERE reminder_id IN (SELECT id FROM damir_reminders WHERE owner_id=$1)",
                "DELETE FROM damir_reminders WHERE owner_id=$1", "DELETE FROM damir_telegram_companion WHERE owner_id=$1", "DELETE FROM damir_api_sessions WHERE owner_id=$1"
            })
            {
                await using var cleanup = db.CreateCommand(sql);
                cleanup.Parameters.AddWithValue(options.Scope.OwnerId); await cleanup.ExecuteNonQueryAsync();
            }
        }
        return count;
    }
}
