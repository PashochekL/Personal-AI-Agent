using AiAgent.Tools.Reminders;
using Npgsql;
using NpgsqlTypes;

namespace AiAgent.Api;

public sealed record ReminderClaim(string Id, string DeliveryId, string Token);
public sealed record ReminderDeliveryResult(bool Delivered, bool Permanent = false, int RetryAfterSeconds = 0, bool Unknown = false);

public interface IReminderDelivery
{
    long? BotId { get; }
    Task CheckAsync(CancellationToken ct);
    Task<ReminderDeliveryResult> SendAsync(long recipient, string text, CancellationToken ct);
}

/// <summary>Scoped schedule and transactional outbox. The reminder row serializes all mutations and sending.</summary>
public sealed class PostgresReminderStore(NpgsqlDataSource database, BackendOptions options, TimeProvider clock, IReminderDelivery delivery) : IReminderService
{
    public const int MaxAttempts = 8;
    public static readonly TimeSpan ClaimDuration = TimeSpan.FromMinutes(1);
    private const string Columns = "r.id,r.text,r.status,r.next_at,r.local_time,r.time_zone,r.repeat,r.ambiguous_time,r.last_result,r.last_delivered_at,r.interval_seconds";
    private const string ConnectMessage = "Для напоминаний подключи личный Telegram: запусти damir telegram (или /tg в консоли) и открой свежую ссылку. Затем можно вернуться через /console. Backend должен быть запущен с токеном этого бота.";

    private NpgsqlCommand Scoped(string sql, NpgsqlConnection? connection = null, NpgsqlTransaction? transaction = null)
    {
        var command = connection is null ? database.CreateCommand(sql) : new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(options.Scope.OwnerId); command.Parameters.AddWithValue(options.Scope.ProjectId);
        return command;
    }
    private static void Value(NpgsqlCommand command, object? value, NpgsqlDbType type) =>
        command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value, NpgsqlDbType = type });
    private static Reminder Read(NpgsqlDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3), new(r.GetDateTime(4), r.GetString(5), r.GetString(6), r.GetString(7), r.IsDBNull(10) ? null : r.GetInt32(10)),
        r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9));

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var command = database.CreateCommand("""
            BEGIN;
            SELECT pg_advisory_xact_lock(741029318);
            CREATE TABLE IF NOT EXISTS damir_reminders (
                id text PRIMARY KEY, owner_id text NOT NULL, project_id text NOT NULL, bot_id bigint NOT NULL,
                text text NOT NULL CHECK(length(text) BETWEEN 1 AND 2000),
                status text NOT NULL CHECK(status IN ('active','completed','cancelled','failed','needs_attention')),
                next_at timestamptz, local_time timestamp NOT NULL, time_zone text NOT NULL,
                repeat text NOT NULL CHECK(repeat IN ('none','daily','weekly')),
                ambiguous_time text NOT NULL CHECK(ambiguous_time IN ('ask','earlier','later')),
                revision integer NOT NULL DEFAULT 1, next_attempt_at timestamptz NOT NULL,
                last_result text, last_delivered_at timestamptz,
                created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL,
                CHECK(status <> 'active' OR next_at IS NOT NULL));
            CREATE INDEX IF NOT EXISTS damir_reminders_due ON damir_reminders(owner_id,project_id,next_attempt_at,next_at) WHERE status='active';
            CREATE TABLE IF NOT EXISTS damir_reminder_deliveries (
                id text PRIMARY KEY, reminder_id text NOT NULL REFERENCES damir_reminders(id), revision integer NOT NULL,
                due_at timestamptz NOT NULL, status text NOT NULL CHECK(status IN ('sending','sent','retry','failed','cancelled')),
                attempts integer NOT NULL DEFAULT 0, claim_token text NOT NULL, next_attempt_at timestamptz NOT NULL,
                result text, delivered_at timestamptz, UNIQUE(reminder_id,revision,due_at));
            DO $$ BEGIN
                IF NOT EXISTS (SELECT 1 FROM information_schema.columns
                    WHERE table_schema=current_schema() AND table_name='damir_reminders' AND column_name='interval_seconds') THEN
                    ALTER TABLE damir_reminders ADD COLUMN interval_seconds integer;
                    ALTER TABLE damir_reminders DROP CONSTRAINT damir_reminders_repeat_check;
                    ALTER TABLE damir_reminders ADD CONSTRAINT damir_reminders_repeat_check
                        CHECK(repeat IN ('none','daily','weekly','weekdays','interval'));
                    ALTER TABLE damir_reminders ADD CONSTRAINT damir_reminders_interval_check
                        CHECK((repeat='interval' AND interval_seconds IS NOT NULL AND interval_seconds BETWEEN 60 AND 31536000)
                            OR (repeat<>'interval' AND interval_seconds IS NULL));
                END IF;
            END $$;
            COMMIT;
            """);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<T> SafeAsync<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (Exception e) when (e is NpgsqlException or TimeoutException)
        { throw new ReminderException("База напоминаний недоступна; результат записи может быть неизвестен. Проверь reminders.list перед повтором."); }
    }

    private async Task EnsureBindingAsync(CancellationToken ct)
    {
        if (delivery.BotId is not { } bot) throw new ReminderException(ConnectMessage);
        await using var command = Scoped("SELECT EXISTS(SELECT 1 FROM damir_telegram_companion WHERE owner_id=$1 AND project_id=$2 AND bot_id=$3 AND user_id>0)");
        command.Parameters.AddWithValue(bot);
        if (!(bool)(await command.ExecuteScalarAsync(ct))!) throw new ReminderException(ConnectMessage);
        await delivery.CheckAsync(ct);
    }

    public Task<Reminder> CreateAsync(string text, ReminderSchedule schedule, DateTimeOffset due, CancellationToken ct) => SafeAsync(async () =>
    {
        ReminderTools.ValidateText(text); ValidateSchedule(schedule, due);
        await EnsureBindingAsync(ct);
        var id = Guid.NewGuid().ToString("N");
        await using var command = Scoped("""
            INSERT INTO damir_reminders AS r(id,owner_id,project_id,bot_id,text,status,next_at,local_time,time_zone,repeat,ambiguous_time,next_attempt_at,created_at,updated_at,interval_seconds)
            VALUES($3,$1,$2,$4,$5,'active',$6,$7,$8,$9,$10,$6,$11,$11,$12)
            RETURNING
            """ + " " + Columns);
        command.Parameters.AddWithValue(id); command.Parameters.AddWithValue(delivery.BotId!.Value); command.Parameters.AddWithValue(text);
        command.Parameters.AddWithValue(due.ToUniversalTime()); command.Parameters.AddWithValue(schedule.LocalTime);
        command.Parameters.AddWithValue(schedule.TimeZone); command.Parameters.AddWithValue(schedule.Repeat); command.Parameters.AddWithValue(schedule.AmbiguousTime);
        command.Parameters.AddWithValue(clock.GetUtcNow());
        Value(command, schedule.IntervalSeconds, NpgsqlDbType.Integer);
        await using var reader = await command.ExecuteReaderAsync(ct); await reader.ReadAsync(ct); return Read(reader);
    });

    private void ValidateSchedule(ReminderSchedule schedule, DateTimeOffset due)
    {
        if (schedule.First() != due || due <= clock.GetUtcNow()) throw new ReminderException("Нужно согласованное расписание с будущим временем.");
    }

    public Task<ReminderPage> ListAsync(bool includeInactive, string? afterId, CancellationToken ct) => SafeAsync(async () =>
    {
        if (afterId is not null) ReminderTools.ValidId(afterId);
        await using var command = Scoped($"SELECT {Columns} FROM damir_reminders r WHERE owner_id=$1 AND project_id=$2 AND ($3 OR status IN ('active','failed','needs_attention')) AND ($4::text IS NULL OR id>$4) ORDER BY id LIMIT 21");
        command.Parameters.AddWithValue(includeInactive); Value(command, afterId, NpgsqlDbType.Text);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var items = new List<Reminder>();
        while (await reader.ReadAsync(ct)) items.Add(Read(reader));
        var next = items.Count > 20 ? items[19].Id : null;
        return new ReminderPage(items.Take(20).ToArray(), next);
    });

    private async Task<Reminder> LockAsync(string id, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        ReminderTools.ValidId(id);
        await using var command = Scoped($"SELECT {Columns} FROM damir_reminders r WHERE owner_id=$1 AND project_id=$2 AND id=$3 FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : throw new ReminderException("Напоминание не найдено в текущем проекте.");
    }

    private static async Task InvalidateAsync(string id, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("UPDATE damir_reminder_deliveries SET status='cancelled',result='cancelled_before_send' WHERE reminder_id=$1 AND status IN ('sending','retry')", connection, transaction);
        command.Parameters.AddWithValue(id); await command.ExecuteNonQueryAsync(ct);
    }

    public Task<Reminder> CancelAsync(string id, CancellationToken ct) => SafeAsync(async () =>
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var current = await LockAsync(id, connection, transaction, ct);
        if (current.Status == "completed") throw new ReminderException("Напоминание уже отправлено; отозвать сообщение Telegram нельзя.");
        await InvalidateAsync(id, connection, transaction, ct);
        await using var command = Scoped("UPDATE damir_reminders SET status='cancelled',next_at=NULL,revision=revision+1,updated_at=$4 WHERE owner_id=$1 AND project_id=$2 AND id=$3", connection, transaction);
        command.Parameters.AddWithValue(id); command.Parameters.AddWithValue(clock.GetUtcNow()); await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return current with { Status = "cancelled", NextAt = null };
    });

    public Task<Reminder> UpdateAsync(string id, string? text, ReminderSchedule? schedule, DateTimeOffset? due, CancellationToken ct) => SafeAsync(async () =>
    {
        if (text is not null) ReminderTools.ValidateText(text);
        if (text is null && schedule is null || (schedule is null) != (due is null)) throw new ReminderException("Нужен новый текст или полное расписание.");
        if (schedule is not null) ValidateSchedule(schedule, due!.Value);
        await EnsureBindingAsync(ct);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var current = await LockAsync(id, connection, transaction, ct);
        if (current.Status is "cancelled" or "completed") throw new ReminderException("Напоминание завершено или отменено. Создай новое.");
        if (current.Status != "active" && schedule is null) throw new ReminderException("Для возобновления укажи новое будущее расписание.");
        var next = due ?? current.NextAt;
        var updatedSchedule = schedule ?? current.Schedule;
        await InvalidateAsync(id, connection, transaction, ct);
        await using var command = Scoped("""
            UPDATE damir_reminders AS r SET text=$4,local_time=$5,time_zone=$6,repeat=$7,ambiguous_time=$8,next_at=$9,
                next_attempt_at=$9,status='active',revision=revision+1,last_result=NULL,updated_at=$10,bot_id=$11,interval_seconds=$12
            WHERE owner_id=$1 AND project_id=$2 AND id=$3 RETURNING
            """ + " " + Columns, connection, transaction);
        command.Parameters.AddWithValue(id); command.Parameters.AddWithValue(text ?? current.Text); command.Parameters.AddWithValue(updatedSchedule.LocalTime);
        command.Parameters.AddWithValue(updatedSchedule.TimeZone); command.Parameters.AddWithValue(updatedSchedule.Repeat); command.Parameters.AddWithValue(updatedSchedule.AmbiguousTime);
        command.Parameters.AddWithValue(next!.Value); command.Parameters.AddWithValue(clock.GetUtcNow()); command.Parameters.AddWithValue(delivery.BotId!.Value);
        Value(command, updatedSchedule.IntervalSeconds, NpgsqlDbType.Integer);
        Reminder updated;
        await using (var reader = await command.ExecuteReaderAsync(ct)) { await reader.ReadAsync(ct); updated = Read(reader); }
        await transaction.CommitAsync(ct); return updated;
    });

    public Task<Reminder> SnoozeAsync(string id, int seconds, CancellationToken ct) => SafeAsync(async () =>
    {
        ReminderTools.ValidId(id);
        if (seconds is < 1 or > 31536000) throw new ReminderException("Перенос: от 1 до 31536000 секунд.");
        await EnsureBindingAsync(ct);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var current = await LockAsync(id, connection, transaction, ct);
        if (current.Status != "active" || current.NextAt is null) throw new ReminderException("Отложить можно только активное напоминание.");
        var now = clock.GetUtcNow();
        var due = (current.NextAt > now ? current.NextAt.Value : now).AddSeconds(seconds);
        await InvalidateAsync(id, connection, transaction, ct);
        await using var command = Scoped("""
            UPDATE damir_reminders AS r SET next_at=$4,next_attempt_at=$4,revision=revision+1,last_result=NULL,updated_at=$5
            WHERE owner_id=$1 AND project_id=$2 AND id=$3 RETURNING
            """ + " " + Columns, connection, transaction);
        command.Parameters.AddWithValue(id); command.Parameters.AddWithValue(due); command.Parameters.AddWithValue(now);
        Reminder updated;
        await using (var reader = await command.ExecuteReaderAsync(ct)) { await reader.ReadAsync(ct); updated = Read(reader); }
        await transaction.CommitAsync(ct); return updated;
    });

    /// <summary>Persists an attempt BEFORE network I/O; crash recovery cannot reset the retry budget.</summary>
    public async Task<ReminderClaim?> ClaimAsync(CancellationToken ct = default)
    {
        if (delivery.BotId is not { } bot) return null;
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow();
        await using var select = Scoped("""
            SELECT r.id,r.revision,r.next_at FROM damir_reminders r
            WHERE r.owner_id=$1 AND r.project_id=$2 AND r.bot_id=$3 AND r.status='active' AND r.next_at<=$4 AND r.next_attempt_at<=$4
                AND EXISTS(SELECT 1 FROM damir_telegram_companion c WHERE c.owner_id=r.owner_id AND c.project_id=r.project_id AND c.bot_id=r.bot_id AND c.user_id>0)
            ORDER BY r.next_attempt_at,r.id LIMIT 1 FOR UPDATE OF r SKIP LOCKED
            """, connection, transaction);
        select.Parameters.AddWithValue(bot); select.Parameters.AddWithValue(now);
        string id; int revision; DateTimeOffset due;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            id = reader.GetString(0); revision = reader.GetInt32(1); due = reader.GetFieldValue<DateTimeOffset>(2);
        }
        var token = Guid.NewGuid().ToString("N");
        await using var claim = new NpgsqlCommand("""
            INSERT INTO damir_reminder_deliveries(id,reminder_id,revision,due_at,status,attempts,claim_token,next_attempt_at,result)
            VALUES($1,$2,$3,$4,'sending',1,$5,$6,'in_flight')
            ON CONFLICT(reminder_id,revision,due_at) DO UPDATE SET status='sending',attempts=damir_reminder_deliveries.attempts+1,
                claim_token=$5,next_attempt_at=$6,result=CASE WHEN damir_reminder_deliveries.status='sending' THEN 'delivery_unknown' ELSE 'in_flight' END
            WHERE damir_reminder_deliveries.status IN ('sending','retry') AND damir_reminder_deliveries.attempts<$7
            RETURNING id
            """, connection, transaction);
        claim.Parameters.AddWithValue(Guid.NewGuid().ToString("N")); claim.Parameters.AddWithValue(id); claim.Parameters.AddWithValue(revision);
        claim.Parameters.AddWithValue(due); claim.Parameters.AddWithValue(token); claim.Parameters.AddWithValue(now + ClaimDuration); claim.Parameters.AddWithValue(MaxAttempts);
        var deliveryId = (string?)await claim.ExecuteScalarAsync(ct);
        await using var update = new NpgsqlCommand(deliveryId is null
            ? "UPDATE damir_reminders SET status='failed',last_result='retry_limit_or_unknown',updated_at=$2 WHERE id=$1"
            : "UPDATE damir_reminders SET next_attempt_at=$2 WHERE id=$1", connection, transaction);
        update.Parameters.AddWithValue(id); update.Parameters.AddWithValue(deliveryId is null ? now : now + ClaimDuration); await update.ExecuteNonQueryAsync(ct);
        if (deliveryId is null)
        {
            await using var exhausted = new NpgsqlCommand("UPDATE damir_reminder_deliveries SET status='failed',result='retry_limit_or_unknown' WHERE reminder_id=$1 AND status IN ('sending','retry')", connection, transaction);
            exhausted.Parameters.AddWithValue(id); await exhausted.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return deliveryId is null ? null : new(id, deliveryId, token);
    }

    public async Task<bool> DeliverAsync(ReminderClaim claim, CancellationToken ct = default)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Same lock as cancel/update, retained across the bounded network call. No lease-only sending.
        await using var select = Scoped($"""
            SELECT {Columns},c.user_id,d.attempts,d.due_at FROM damir_reminders r
            JOIN damir_reminder_deliveries d ON d.reminder_id=r.id AND d.revision=r.revision
            JOIN damir_telegram_companion c ON c.bot_id=r.bot_id AND c.owner_id=r.owner_id AND c.project_id=r.project_id
            WHERE r.owner_id=$1 AND r.project_id=$2 AND r.id=$3 AND d.id=$4 AND d.claim_token=$5
                AND r.status='active' AND d.status='sending' AND c.user_id>0 AND r.bot_id=$6
            FOR UPDATE OF r SKIP LOCKED
            """, connection, transaction);
        select.Parameters.AddWithValue(claim.Id); select.Parameters.AddWithValue(claim.DeliveryId); select.Parameters.AddWithValue(claim.Token);
        select.Parameters.AddWithValue(delivery.BotId ?? 0);
        Reminder reminder; long recipient; int attempts; DateTimeOffset due;
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return false;
            reminder = Read(reader); recipient = reader.GetInt64(11); attempts = reader.GetInt32(12); due = reader.GetFieldValue<DateTimeOffset>(13);
        }
        // Rechecking under the row lock fences cancelled, edited and reclaimed work.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        ReminderDeliveryResult result;
        try { result = await delivery.SendAsync(recipient, "🔔 Напоминание: " + reminder.Text, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { result = new(false, Unknown: true); }
        var now = clock.GetUtcNow();
        var last = result.Delivered ? "sent" : result.Permanent ? "telegram_rejected" : result.Unknown ? "delivery_unknown" : "telegram_retry";
        var status = reminder.Status;
        DateTimeOffset? next = reminder.NextAt;
        if (result.Delivered)
        {
            try { next = reminder.Schedule.NextAfter(now > due ? now : due); status = next is null ? "completed" : "active"; }
            catch (Exception e) when (e is ReminderException or ArgumentOutOfRangeException)
            { next = null; status = "needs_attention"; last = "sent_schedule_needs_attention"; }
        }
        else if (result.Permanent || attempts >= MaxAttempts) status = "failed";
        var retryAt = result.Delivered ? next ?? now : now.AddSeconds(Math.Max(result.RetryAfterSeconds, Math.Min(3600, 5 * Math.Pow(2, attempts - 1))));
        await using var finish = new NpgsqlCommand("UPDATE damir_reminder_deliveries SET status=$2,result=$3,delivered_at=$4,next_attempt_at=$5 WHERE id=$1", connection, transaction);
        finish.Parameters.AddWithValue(claim.DeliveryId); finish.Parameters.AddWithValue(result.Delivered ? "sent" : status == "failed" ? "failed" : "retry");
        finish.Parameters.AddWithValue(last); Value(finish, result.Delivered ? now : null, NpgsqlDbType.TimestampTz); finish.Parameters.AddWithValue(retryAt);
        await finish.ExecuteNonQueryAsync(ct);
        await using var save = new NpgsqlCommand("UPDATE damir_reminders SET status=$2,next_at=$3,next_attempt_at=$4,last_result=$5,last_delivered_at=COALESCE($6,last_delivered_at),updated_at=$7 WHERE id=$1", connection, transaction);
        save.Parameters.AddWithValue(claim.Id); save.Parameters.AddWithValue(status); Value(save, next, NpgsqlDbType.TimestampTz);
        save.Parameters.AddWithValue(retryAt); save.Parameters.AddWithValue(last); Value(save, result.Delivered ? now : null, NpgsqlDbType.TimestampTz); save.Parameters.AddWithValue(now);
        await save.ExecuteNonQueryAsync(ct); await transaction.CommitAsync(ct);
        return true;
    }
}
