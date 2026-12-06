using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiAgent.Memory;
using AiAgent.Shared;
using AiAgent.Observability;
using System.Diagnostics;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;
using StackExchange.Redis;

namespace AiAgent.Api;

public static class BackendApplication
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };

    public static async Task<WebApplication> BuildAsync(BackendOptions options, IBackendAgentFactory? agentFactory = null, CancellationToken ct = default,
        IReminderDelivery? reminderDelivery = null)
    {
        options.Validate();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.WebHost.UseUrls(options.Url);
        builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 131072);
        // Do not log URLs, bodies, connection strings, authentication headers or provider exceptions.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(console => { console.IncludeScopes = true; console.UseUtcTimestamp = true; console.TimestampFormat = "O"; });
        builder.Services.AddDamirTelemetry(ObservabilityOptions.FromEnvironment());
        builder.Services.AddSingleton(options);
        builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(options.Database));
        builder.Services.AddSingleton<PostgresTaskStore>();
        builder.Services.AddSingleton<TaskSkillNotifications>();
        builder.Services.AddSingleton<PostgresContextStore>();
        builder.Services.AddSingleton<CalendarServices>();
        builder.Services.AddSingleton(provider => new GatewayBudget(provider.GetRequiredService<NpgsqlDataSource>(), options.Scope, BudgetSettings.FromEnvironment(), options.Clock));
        builder.Services.AddSingleton(options.Clock);
        if (reminderDelivery is null)
            builder.Services.AddSingleton<IReminderDelivery>(_ => new TelegramReminderDelivery(Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN")));
        else builder.Services.AddSingleton(reminderDelivery);
        builder.Services.AddSingleton<PostgresReminderStore>();
        builder.Services.AddHostedService<ReminderWorker>();
        builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var settings = ConfigurationOptions.Parse(options.Redis);
            settings.AbortOnConnectFail = false; settings.ConnectTimeout = 3000; settings.AsyncTimeout = 3000;
            return ConnectionMultiplexer.Connect(settings);
        });
        builder.Services.AddSingleton<RedisTaskQueue>();
        if (agentFactory is null) builder.Services.AddSingleton<IBackendAgentFactory, CoreAgentFactory>();
        else builder.Services.AddSingleton(agentFactory);
        builder.Services.AddSingleton<AgentWorker>();
        builder.Services.AddHostedService(provider => provider.GetRequiredService<AgentWorker>());
        var app = builder.Build();
        try
        {
            await app.Services.GetRequiredService<PostgresTaskStore>().InitializeAsync(ct);
            await app.Services.GetRequiredService<GatewayBudget>().InitializeAsync(ct);
            await app.Services.GetRequiredService<PostgresReminderStore>().InitializeAsync(ct);
            await app.Services.GetRequiredService<PostgresContextStore>().InitializeAsync(ct);
            if (app.Services.GetRequiredService<IBackendAgentFactory>() is CoreAgentFactory core) await core.InitializeAsync(ct);
        }
        catch { await app.DisposeAsync(); throw; }

        var keyHash = SHA256.HashData(Encoding.UTF8.GetBytes(options.ApiKey));
        app.Use(async (context, next) =>
        {
            // Use route templates, never paths, query strings, headers or bodies.
            // ASP.NET creates an ambient activity even without instrumentation. Its unsampled
            // flag must not suppress our root trace when the client supplied no traceparent.
            // Use only the explicit remote parent, and restore the framework activity afterward.
            var frameworkActivity = Activity.Current;
            ActivityContext.TryParse(context.Request.Headers["traceparent"].ToString(), null, isRemote: true, out var remoteParent);
            Activity.Current = null;
            var activity = AgentTelemetry.Source.StartActivity("http.request", ActivityKind.Server, remoteParent);
            activity?.SetTag("http.route", (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched");
            activity?.SetTag("http.request.method", context.Request.Method is "GET" or "POST" ? context.Request.Method : "OTHER");
            try { await next(context); }
            catch { activity?.SetStatus(ActivityStatusCode.Error); throw; }
            finally
            {
                activity?.SetTag("http.response.status_code", context.Response.StatusCode);
                if (context.Response.StatusCode >= 500) activity?.SetStatus(ActivityStatusCode.Error);
                activity?.Dispose();
                Activity.Current = frameworkActivity;
            }
        });
        app.Use(async (context, next) =>
        {
            if (context.Request.Path != "/health/live" && context.Request.Path != "/dashboard")
            {
                var header = context.Request.Headers.Authorization.ToString();
                if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || header.Length > 520 ||
                    !CryptographicOperations.FixedTimeEquals(keyHash, SHA256.HashData(Encoding.UTF8.GetBytes(header[7..]))))
                { context.Response.StatusCode = 401; return; }
            }
            try { await next(context); }
            catch (TaskAdmissionException e) { context.Response.StatusCode = e.StatusCode; await context.Response.WriteAsJsonAsync(new { error = e.Message }, context.RequestAborted); }
            catch (AiAgent.Integrations.IntegrationException e) { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = e.Message }, context.RequestAborted); }
            catch (HttpRequestException) { context.Response.StatusCode = 502; await context.Response.WriteAsJsonAsync(new { error = "External integration unavailable; check event list before retrying a change." }, context.RequestAborted); }
            catch (Exception e) when (e is JsonException or BadHttpRequestException)
            { context.Response.StatusCode = e is BadHttpRequestException bad ? bad.StatusCode : 400; await context.Response.WriteAsJsonAsync(new { error = "Invalid request body." }, context.RequestAborted); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            catch (Exception e) when (e is NpgsqlException or RedisException or TimeoutException)
            { context.Response.StatusCode = 503; await context.Response.WriteAsJsonAsync(new { error = "Backend dependency unavailable. Check task status before retrying a submission." }, context.RequestAborted); }
            catch (Exception e) when (e is AgentError or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or YamlDotNet.Core.YamlException)
            { context.Response.StatusCode = 503; await context.Response.WriteAsJsonAsync(new { error = "Console service unavailable. Check gateway and project configuration." }, context.RequestAborted); }
        });
        static IResult Model<T>(T model, int code = 200) where T : ExchangeModel => Results.Content(ContractJson.Serialize(model), "application/json", statusCode: code);
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/spending", async (GatewayBudget budget, HttpContext context, CancellationToken token) =>
        { context.Response.Headers.CacheControl = "no-store"; return Results.Json(await budget.SnapshotAsync(token)); });
        app.MapGet("/dashboard", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            return Results.Content(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "spending.html")), "text/html");
        });
        app.MapGet("/identity", (BackendOptions configured) => Results.Json(new { owner_id = configured.Scope.OwnerId, project_id = configured.Scope.ProjectId }));
        app.MapGet("/calendar/events/{id}/deletion", async (string id, CalendarServices calendars, CancellationToken token) =>
            Results.Json(await calendars.Google.PreviewDeleteAsync(id, token)));
        app.MapPost("/calendar/events/{id}/delete", async (string id, HttpContext context, CalendarServices calendars, CancellationToken token) =>
        {
            var request = await JsonSerializer.DeserializeAsync<CalendarDeleteRequest>(context.Request.Body, Json, token);
            if (request is not { Confirmed: true, Etag: not null }) throw new TaskAdmissionException(400, "Explicit confirmation and current etag required.");
            return Results.Json(await calendars.Google.DeleteConfirmedAsync(id, request.Etag, token));
        });
        app.MapGet("/health/ready", async (PostgresTaskStore store, RedisTaskQueue queue, AgentWorker worker, CancellationToken token) =>
        {
            await store.HasSessionAsync("health", token);
            await queue.PingAsync().WaitAsync(token);
            return worker.Ready ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503);
        });
        app.MapPost("/sessions", async (HttpContext context, PostgresTaskStore store, CancellationToken token) =>
        {
            var session = await store.CreateSessionAsync(token);
            context.Response.Headers.Location = "/sessions/" + session.SessionId;
            return Model(session, 201);
        });
        app.MapGet("/sessions", async (PostgresTaskStore store, CancellationToken token) => Results.Json(await store.ListSessionsAsync(token)));
        app.MapPost("/sessions/named/{name}", async (string name, PostgresTaskStore store, CancellationToken token) =>
            Model(await store.ResolveSessionAsync(name, token)));
        app.MapGet("/console", async (IBackendAgentFactory factory, CancellationToken token) =>
            factory is CoreAgentFactory core ? Results.Json(await core.CatalogAsync(token)) : Results.StatusCode(501));
        app.MapGet("/sessions/{id}/usage", async (string id, PostgresTaskStore store, IBackendAgentFactory factory, CancellationToken token) =>
        {
            if (!await store.HasSessionAsync(id, token)) return Results.NotFound();
            if (factory is not CoreAgentFactory core) return Results.StatusCode(501);
            var usage = await core.UsageAsync(id, token);
            return Results.Json(new { input = usage.Input, output = usage.Output, total = usage.Total, missing_usage_responses = usage.MissingUsageResponses });
        });
        app.MapGet("/sessions/{id}", async (string id, PostgresTaskStore store, CancellationToken token) =>
            await store.HasSessionAsync(id, token) ? Model(new Session { SessionId = id }) : Results.NotFound());
        app.MapGet("/sessions/{id}/messages", async (string id, PostgresTaskStore store, PostgresContextStore history, CancellationToken token) =>
        {
            if (!await store.HasSessionAsync(id, token)) return Results.NotFound();
            var messages = await history.GetMessagesAsync(id, token);
            return Results.Content("[" + string.Join(",", messages.Select(ContractJson.Serialize)) + "]", "application/json");
        });
        app.MapGet("/sessions/{id}/tasks/latest", async (string id, PostgresTaskStore store, CancellationToken token) =>
        {
            if (!await store.HasSessionAsync(id, token)) return Results.NotFound();
            return await store.LatestAsync(id, token) is { } task ? Model(task) : Results.NoContent();
        });
        app.MapPost("/tasks", async (HttpContext context, PostgresTaskStore store, IBackendAgentFactory factory, CancellationToken token) =>
        {
            if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
            var request = await JsonSerializer.DeserializeAsync<TaskRequest>(context.Request.Body, Json, token)
                ?? throw new TaskAdmissionException(400, "Request body required.");
            request.Selection.Validate();
            if (request.Channel is not ("console" or "telegram")) throw new TaskAdmissionException(400, "Invalid input channel.");
            var requestKey = context.Request.Headers.TryGetValue("Idempotency-Key", out var key) ? key.ToString() : null;
            if (string.IsNullOrWhiteSpace(request.SessionId)) throw new TaskAdmissionException(400, "Session required.");
            // A lost receipt can be recovered even if Gateway or the selected skill is now unavailable.
            if (await store.ReplayAsync(request, requestKey, token) is { } replay) return Model(replay, 202);
            if (factory is CoreAgentFactory core) await core.ValidateAsync(request.Selection, token);
            else if (request.Selection != new TaskSelection()) throw new TaskAdmissionException(400, "Console operations unavailable.");
            var task = await store.SubmitAsync(request, requestKey, token);
            context.Response.Headers.Location = "/tasks/" + task.TaskId;
            return Model(task, 202);
        });
        app.MapGet("/tasks/{id}", async (string id, PostgresTaskStore store, CancellationToken token) =>
            await store.GetAsync(id, token) is { } task ? Model(task) : Results.NotFound());
        app.MapGet("/tasks/{id}/skills", async (string id, PostgresTaskStore store, TaskSkillNotifications notifications, CancellationToken token) =>
            await store.GetAsync(id, token) is not null ? Results.Json(new { skills = notifications.Get(id) }) : Results.NotFound());
        app.MapPost("/tasks/{id}/cancel", async (string id, PostgresTaskStore store, CancellationToken token) =>
            await store.CancelAsync(id, token) is { } task ? Model(task, 202) : Results.NotFound());
        app.MapTelegramCompanion();
        return app;
    }
}

public sealed record CalendarDeleteRequest(bool Confirmed, string Etag);
