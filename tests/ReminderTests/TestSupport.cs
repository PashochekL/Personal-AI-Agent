using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace ReminderTesting;

public sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    private long _ticks = now.UtcTicks;
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

/// <summary>Real TelegramApi uses this handler. No external traffic or credentials.</summary>
public sealed class ReminderTelegramStub : HttpMessageHandler
{
    public const long Bot = 424242;
    public const long Owner = 900001;
    public const string Token = "424242:synthetic_not_a_real_secret";
    public ConcurrentQueue<(long Recipient, string Text)> Messages { get; } = new();
    public int Attempts;
    public HttpStatusCode? Error { get; set; }
    public int RetryAfter { get; set; } = 7;
    public bool LoseReceipt { get; set; }
    public bool IdentityUnavailable { get; set; }
    public TaskCompletionSource? Entered { get; set; }
    public TaskCompletionSource? Release { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri!.Segments.Last() == "getMe")
            return IdentityUnavailable ? Reply("{}", HttpStatusCode.Unauthorized) : Reply(JsonSerializer.Serialize(new { ok = true, result = new { id = Bot, is_bot = true, username = "synthetic_bot" } }));
        if (request.RequestUri.Segments.Last() != "sendMessage") throw new Exception("Unexpected Telegram method");
        Interlocked.Increment(ref Attempts);
        Entered?.TrySetResult();
        if (Release is not null) await Release.Task.WaitAsync(ct);
        if (Error is { } error) return Reply(JsonSerializer.Serialize(new { ok = false, parameters = new { retry_after = RetryAfter }, description = "private synthetic response" }), error);
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        if (body.RootElement.TryGetProperty("parse_mode", out _)) throw new Exception("Reminder should be plain text");
        var text = body.RootElement.GetProperty("text").GetString()!;
        if (text.Length > 4096) throw new Exception("Message too long");
        Messages.Enqueue((body.RootElement.GetProperty("chat_id").GetInt64(), text));
        if (LoseReceipt) { LoseReceipt = false; throw new HttpRequestException("synthetic secret URL"); }
        return Reply("{\"ok\":true,\"result\":{\"message_id\":1}}");
    }
    private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
