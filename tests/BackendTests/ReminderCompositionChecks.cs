using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiAgent.Api;
using AiAgent.Http;
using AiAgent.Shared;
using AiAgent.Tools.Reminders;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using ReminderTesting;
using TaskStatus = AiAgent.Shared.TaskStatus;

/// <summary>Production CLI -> HTTP -> Redis -> Core -> ITool -> PostgreSQL -> background Telegram delivery.</summary>
internal static class ReminderCompositionChecks
{
    public static async Task<int> RunAsync(BackendOptions original)
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2027-01-01T10:00Z"));
        var options = new BackendOptions { Database = original.Database, Redis = original.Redis, ApiKey = original.ApiKey,
            Scope = new() { OwnerId = "reminder-composition-" + Guid.NewGuid().ToString("N"), ProjectId = "synthetic" },
            Clock = clock, Url = "http://127.0.0.1:0", PollInterval = TimeSpan.FromMilliseconds(30) };
        var workspace = Path.Combine(Directory.GetCurrentDirectory(), ".uv-cache", "reminder-composition-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        await using var gateway = builder.Build();
        gateway.MapGet("/models", () => Results.Json(new { data = new[] { new { id = "synthetic-reminders" } } }));
        gateway.MapGet("/utils/model_info", () => Results.Json(new { model_info = new { max_input_tokens = 120000 } }));
        gateway.MapPost("/utils/token_counter", () => Results.Json(new { total_tokens = 100 }));
        string operation = "create", arguments = """{"text":"проверить тесты","after_seconds":120}""";
        var calls = 0;
        var definitionsSeen = true;
        var clockSeen = true;
        string Wire(string name) => "tool_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("reminders." + name))).ToLowerInvariant()[..32];
        gateway.MapPost("/v1/responses", async (HttpContext context) =>
        {
            using var json = await JsonDocument.ParseAsync(context.Request.Body);
            var raw = json.RootElement.GetRawText();
            definitionsSeen &= new[] { "create", "list", "update", "cancel", "snooze" }.All(n => raw.Contains(Wire(n)));
            clockSeen &= raw.Contains("2027-01-01") && raw.Contains("UTC");
            var number = Interlocked.Increment(ref calls);
            if (number % 2 == 1) return Results.Json(new { status = "completed", output = new[] { new { type = "function_call", call_id = "reminder-call-" + number, name = Wire(operation), arguments } } });
            return Results.Json(new { status = "completed", output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "Проверка напоминания выполнена." } } } } });
        });
        await gateway.StartAsync();
        var changes = new Dictionary<string, string?>
        {
            ["AGENT_WORKSPACE"] = workspace, ["LITELLM_API_KEY"] = "synthetic-key", ["LITELLM_BASE_URL"] = Address(gateway),
            ["DEFAULT_MODEL"] = "synthetic-reminders", ["DAMIR_MEMORY_ENABLED"] = "0", ["DAMIR_GITHUB_MCP"] = "0",
            ["DAMIR_CONTEXT_TOKENS"] = "120000", ["DAMIR_TIMEZONE"] = "UTC", ["TELEGRAM_BOT_TOKEN"] = null,
            ["DAMIR_TELEGRAM_AUTO_OPEN"] = "0", ["DAMIR_OBSERVABILITY_ENABLED"] = "0"
        };
        var previous = changes.ToDictionary(p => p.Key, p => Environment.GetEnvironmentVariable(p.Key));
        var count = 0;
        void Check(bool success, string name) { if (!success) throw new Exception("FAIL: " + name); count++; Console.WriteLine("PASS: " + name); }
        using var stub = new ReminderTelegramStub(); using var delivery = new TelegramReminderDelivery(ReminderTelegramStub.Token, stub);
        WebApplication? app = null;
        await using var db = NpgsqlDataSource.Create(options.Database);
        using var http = new HttpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60)); var ct = deadline.Token;
        try
        {
            foreach (var pair in changes) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            app = await BackendApplication.BuildAsync(options, ct: ct, reminderDelivery: delivery); await app.StartAsync(ct);
            var backend = new BackendClient(http, new Uri(Address(app)), options.ApiKey);
            var session = await backend.ResolveSessionAsync("cli-process-test", ct);
            var lease = Guid.NewGuid().ToString("N");
            var code = await backend.TelegramLinkAsync(session.SessionId, ReminderTelegramStub.Bot, lease, null, null, ct);
            await backend.TelegramConnectAsync(ReminderTelegramStub.Bot, lease, code, ReminderTelegramStub.Owner, ct);
            await backend.ReturnToConsoleAsync(session.SessionId, ct);
            var cli = await CliCompositionChecks.RunCliAsync(new Uri(Address(app)), options.ApiKey, "Напомни мне через 2 минуты проверить тесты.\n/exit\n");
            Check(cli.ExitCode == 0 && cli.Output.Contains("Проверка напоминания выполнена."), "real macOS CLI process accepts natural reminder request through production backend");
            var store = app.Services.GetRequiredService<PostgresReminderStore>();
            var created = (await store.ListAsync(false, null, ct)).Items.Single();
            Check(created.Text == "проверить тесты" && created.NextAt == clock.GetUtcNow().AddMinutes(2) && definitionsSeen && clockSeen,
                "Core advertises all reminder tools with current time and persists relative schedule");
            var history = await backend.MessagesAsync(session.SessionId, ct);
            Check(history.Any(m => m.ToolCalls.Any(t => t.Name == "reminders.create")) && history.Any(m => m.Role == "tool" && m.Content!.Contains(created.Id)), "tool calling and successful result are recorded in shared history");

            async Task Run(string prompt, string name, object args)
            {
                operation = name; arguments = JsonSerializer.Serialize(args);
                var task = await backend.SubmitAsync(new(session.SessionId, prompt, RequestKey: Guid.NewGuid().ToString("N")), ct);
                Check((await backend.WaitAsync(task.TaskId, ct)).Status == TaskStatus.COMPLETED, "Core completes reminders." + name);
            }
            await Run("Какие у меня есть напоминания?", "list", new { });
            await Run("Перенеси напоминание на три минуты вперёд и измени текст", "update", new { id = created.Id, after_seconds = 180, text = "новый текст" });
            Check((await store.ListAsync(false, null, ct)).Items.Single() is { Text: "новый текст" } updated && updated.NextAt == clock.GetUtcNow().AddMinutes(3), "update through Core changes actual persisted reminder");
            await Run("Отложи ближайшее уведомление ещё на десять минут", "snooze", new { id = created.Id, after_seconds = 600 });
            Check((await store.ListAsync(false, null, ct)).Items.Single().NextAt == clock.GetUtcNow().AddMinutes(13), "snooze through Core changes only nearest persisted time");
            await Run("Отмени напоминание", "cancel", new { id = created.Id });
            Check((await store.ListAsync(false, null, ct)).Items.Count == 0, "cancel through Core removes active schedule");
            await Run("Напомни через две минуты после перезапуска", "create", new { text = "после перезапуска", after_seconds = 120 });
            await app.StopAsync(ct); await app.DisposeAsync(); app = null;
            clock.Advance(TimeSpan.FromMinutes(3));
            app = await BackendApplication.BuildAsync(options, ct: ct, reminderDelivery: delivery); await app.StartAsync(ct);
            store = app.Services.GetRequiredService<PostgresReminderStore>();
            while ((await store.ListAsync(false, null, ct)).Items.Any()) await Task.Delay(20, ct);
            Check(stub.Messages.Count == 1 && stub.Messages.Single().Text == "🔔 Напоминание: после перезапуска", "backend restart delivers CLI-created overdue reminder without polling companion or new message");
            Check(stub.Messages.All(m => m.Recipient == ReminderTelegramStub.Owner), "production composition uses only the linked private recipient");
        }
        finally
        {
            if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); }
            foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            await gateway.StopAsync(); Directory.Delete(workspace);
            foreach (var sql in new[]
            {
                "DELETE FROM damir_reminder_deliveries WHERE reminder_id IN (SELECT id FROM damir_reminders WHERE owner_id=$1)",
                "DELETE FROM damir_reminders WHERE owner_id=$1",
                "DELETE FROM damir_telegram_companion WHERE owner_id=$1",
                "DELETE FROM damir_api_tasks WHERE session_id IN (SELECT session_id FROM damir_api_sessions WHERE owner_id=$1)",
                "DELETE FROM damir_demo_history WHERE session_id IN (SELECT session_id FROM damir_api_sessions WHERE owner_id=$1)",
                "DELETE FROM damir_demo_context WHERE session_id IN (SELECT session_id FROM damir_api_sessions WHERE owner_id=$1)",
                "DELETE FROM damir_demo_usage WHERE session_id IN (SELECT session_id FROM damir_api_sessions WHERE owner_id=$1)",
                "DELETE FROM damir_api_sessions WHERE owner_id=$1"
            })
            {
                await using var cleanup = db.CreateCommand(sql); cleanup.Parameters.AddWithValue(options.Scope.OwnerId); await cleanup.ExecuteNonQueryAsync();
            }
        }
        return count;
    }
    private static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
}
