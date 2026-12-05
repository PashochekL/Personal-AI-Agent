using AiAgent.Api;
using AiAgent.Shared;
using Npgsql;

static class MigrationChecks
{
    public static async Task<int> RunAsync(string database)
    {
        // A unique disposable schema, never DROP/ALTER the user's tables to simulate an old version.
        var schema = "reminder_migration_" + Guid.NewGuid().ToString("N");
        await using var admin = NpgsqlDataSource.Create(database);
        await using (var create = admin.CreateCommand($"CREATE SCHEMA {schema}")) await create.ExecuteNonQueryAsync();
        try
        {
            var cs = new NpgsqlConnectionStringBuilder(database) { SearchPath = schema }.ConnectionString;
            await using var db = NpgsqlDataSource.Create(cs);
            await using (var legacy = db.CreateCommand("""
                CREATE TABLE damir_reminders (
                    id text PRIMARY KEY, owner_id text NOT NULL, project_id text NOT NULL, bot_id bigint NOT NULL,
                    text text NOT NULL CHECK(length(text) BETWEEN 1 AND 2000),
                    status text NOT NULL CHECK(status IN ('active','completed','cancelled','failed','needs_attention')),
                    next_at timestamptz, local_time timestamp NOT NULL, time_zone text NOT NULL,
                    repeat text NOT NULL CHECK(repeat IN ('none','daily','weekly')),
                    ambiguous_time text NOT NULL CHECK(ambiguous_time IN ('ask','earlier','later')),
                    revision integer NOT NULL DEFAULT 1, next_attempt_at timestamptz NOT NULL,
                    last_result text, last_delivered_at timestamptz, created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL,
                    CHECK(status <> 'active' OR next_at IS NOT NULL));
                CREATE TABLE damir_reminder_deliveries (
                    id text PRIMARY KEY, reminder_id text NOT NULL REFERENCES damir_reminders(id), revision integer NOT NULL,
                    due_at timestamptz NOT NULL, status text NOT NULL CHECK(status IN ('sending','sent','retry','failed','cancelled')),
                    attempts integer NOT NULL DEFAULT 0, claim_token text NOT NULL, next_attempt_at timestamptz NOT NULL,
                    result text, delivered_at timestamptz, UNIQUE(reminder_id,revision,due_at));
                INSERT INTO damir_reminders VALUES('aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa','synthetic','migration',1,'old reminder','completed',NULL,
                    '2026-12-01 10:00','UTC','none','ask',4,'2026-12-01 10:00Z','sent','2026-12-01 10:00Z','2026-12-01 09:00Z','2026-12-01 10:00Z');
                INSERT INTO damir_reminder_deliveries VALUES('old-delivery','aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa',4,'2026-12-01 10:00Z',
                    'sent',2,'old-claim','2026-12-01 10:00Z','sent','2026-12-01 10:00Z');
                """)) await legacy.ExecuteNonQueryAsync();
            var options = new BackendOptions { Database = cs, Redis = "unused", ApiKey = new string('s', 32), Scope = new MemoryScope { OwnerId = "synthetic", ProjectId = "migration" } };
            using var delivery = new TelegramReminderDelivery(null);
            var store = new PostgresReminderStore(db, options, TimeProvider.System, delivery);
            await store.InitializeAsync(); await store.InitializeAsync();
            var old = (await store.ListAsync(true, null, default)).Items.Single();
            if (old.Text != "old reminder" || old.Status != "completed" || old.Schedule.IntervalSeconds is not null || old.LastResult != "sent")
                throw new Exception("FAIL: legacy reminder migration lost data");
            Console.WriteLine("PASS: compatible migration preserves legacy reminder and is idempotent");
            await using var history = db.CreateCommand("SELECT attempts FROM damir_reminder_deliveries WHERE id='old-delivery' AND status='sent' AND revision=4");
            if ((int?)await history.ExecuteScalarAsync() != 2) throw new Exception("FAIL: migration lost delivery history");
            Console.WriteLine("PASS: compatible migration preserves delivery revision and attempts");
            return 2;
        }
        finally
        {
            await using var cleanup = admin.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
