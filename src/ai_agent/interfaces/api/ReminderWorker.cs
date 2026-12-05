using System.Globalization;
using AiAgent.Telegram;
using AiAgent.Tools.Reminders;

namespace AiAgent.Api;

/// <summary>Reuses the Bot API transport; does not receive messages or start an agent loop.</summary>
public sealed class TelegramReminderDelivery : IReminderDelivery, IDisposable
{
    private readonly HttpClient _http;
    private readonly TelegramApi? _api;
    private readonly SemaphoreSlim _identityGate = new(1);
    private bool _verified;
    public long? BotId { get; }

    public TelegramReminderDelivery(string? token, HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        if (!string.IsNullOrWhiteSpace(token) && token.IndexOf(':') is > 0 and var separator &&
            long.TryParse(token.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var bot) && bot > 0)
        { BotId = bot; _api = new TelegramApi(_http, token); }
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        if (_api is null) throw new ReminderException("Telegram не настроен. Подключи его через damir telegram или /tg.");
        await _identityGate.WaitAsync(ct);
        try
        {
            if (_verified) return;
            var identity = await _api.IdentityAsync(ct);
            if (!identity.IsBot || identity.Id != BotId) throw new ReminderException("Не удалось подтвердить бота для напоминаний. Проверь подключение Telegram.");
            _verified = true;
        }
        catch (TelegramException) { throw new ReminderException("Telegram недоступен. Проверь подключение и актуальный токен бота; напоминание не создано."); }
        finally { _identityGate.Release(); }
    }

    public async Task<ReminderDeliveryResult> SendAsync(long recipient, string text, CancellationToken ct)
    {
        if (_api is null) return new(false, Permanent: true);
        try
        {
            await CheckAsync(ct);
            await _api.SendAsync(recipient, text, ct);
            return new(true);
        }
        catch (ReminderException) { return new(false); }
        catch (TelegramException e) { return new(false, e.Fatal, e.RetryAfter, Unknown: e.StatusCode is null or >= 500); }
    }

    public void Dispose() { _http.Dispose(); _identityGate.Dispose(); }
}

public sealed class ReminderWorker(PostgresReminderStore store, ILogger<ReminderWorker> log, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await store.ClaimAsync(stoppingToken) is { } claim) await store.DeliverAsync(claim, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) when (e is Npgsql.NpgsqlException or TimeoutException or OperationCanceledException)
            {
                // Never log exception objects, reminder text, connection strings or Telegram identifiers.
                log.LogWarning("Reminder dependency unavailable; durable work will be retried.");
            }
            // Bounded polling/sending: at most one attempt per second per backend, independent of AgentWorker/Redis.
            try { await Task.Delay(TimeSpan.FromSeconds(1), clock, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
