using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiAgent.Integrations;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

// Host-side helper only. It never gives refresh tokens to the model, browser, or shell sandbox.
if (args.Length is < 3 or > 4 || args.Length == 4 && args[3] != "--replace")
{
    Console.Error.WriteLine("Usage: GoogleCalendarConnect DESKTOP_CLIENT_JSON AUTH_OUTPUT_JSON TEST_CALENDAR_ID [--replace]. Run from your project directory. Keep both files outside the workspace/Git.");
    return 2;
}
try
{
    var cwd = Path.GetFullPath(Directory.GetCurrentDirectory());
    var output = OAuthFiles.OutsideWorkspace(args[1], cwd);
    var credentials = OAuthFiles.OutsideWorkspace(args[0], cwd);
    if (args[2] == "primary" || string.IsNullOrWhiteSpace(args[2])) throw new IntegrationException("Для подключения нужен ID отдельного тестового календаря, не primary.");
    if (File.Exists(output) && args.Length != 4) throw new IntegrationException("Файл уже существует. Для явной замены используй --replace.");
    if (new FileInfo(credentials).Length > 32768) throw new IntegrationException("Слишком большой файл Desktop OAuth.");
    using var config = JsonDocument.Parse(await File.ReadAllTextAsync(credentials));
    var installed = config.RootElement.GetProperty("installed");
    var clientId = installed.GetProperty("client_id").GetString()!; var clientSecret = installed.GetProperty("client_secret").GetString()!;
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
    builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
    await using var callback = builder.Build();
    var proof = OAuthProof.Create(); var code = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    callback.MapGet("/oauth/callback", (HttpContext context) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (!proof.Matches(context.Request.Query["state"])) return Results.BadRequest("Invalid OAuth state.");
        if (context.Request.Query.ContainsKey("error")) { code.TrySetException(new IntegrationException("Авторизация отклонена пользователем.")); return Results.Text("Авторизация отменена. Вернись в терминал."); }
        var value = context.Request.Query["code"].ToString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192) return Results.BadRequest("Missing code.");
        code.TrySetResult(value); return Results.Text("Ответ принят. Вернись в терминал; эту страницу можно закрыть.");
    });
    await callback.StartAsync(timeout.Token);
    var redirect = callback.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/oauth/callback";
    Console.WriteLine("Открой эту ссылку в браузере и выбери свой тестовый Google-аккаунт:");
    Console.WriteLine(proof.AuthorizationUrl(clientId, redirect));
    var authorizationCode = await code.Task.WaitAsync(timeout.Token);
    await callback.StopAsync(timeout.Token);
    using var http = IntegrationHttp.CreateClient();
    var refresh = await proof.ExchangeAsync(http, clientId, clientSecret, redirect, authorizationCode, timeout.Token);
    var authorization = new GoogleAuthorization { ClientId = clientId, ClientSecret = clientSecret, RefreshToken = refresh, CalendarId = args[2],
        OwnerId = Environment.GetEnvironmentVariable("DAMIR_MEMORY_OWNER") ?? "local",
        ProjectId = Environment.GetEnvironmentVariable("DAMIR_MEMORY_PROJECT") ?? "workspace-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cwd))) };
    authorization.Validate(new() { OwnerId = authorization.OwnerId, ProjectId = authorization.ProjectId });
    var parent = Path.GetDirectoryName(output)!;
    if (!Directory.Exists(parent))
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(parent);
        else Directory.CreateDirectory(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    var temporary = output + "." + Guid.NewGuid().ToString("N");
    try
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var file = new FileStream(temporary, options)) await JsonSerializer.SerializeAsync(file, authorization, cancellationToken: timeout.Token);
        _ = OAuthFiles.OutsideWorkspace(output, cwd);
        File.Move(temporary, output, overwrite: args.Length == 4);
    }
    finally { if (File.Exists(temporary)) File.Delete(temporary); }
    Console.WriteLine("OAuth сохранён в выбранном файле. Задай DAMIR_GOOGLE_AUTH_FILE и перезапусти Дамира. Токены не выводятся.");
    return 0;
}
catch (Exception e) when (e is IntegrationException or IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or HttpRequestException or OperationCanceledException)
{
    Console.Error.WriteLine(e is IntegrationException known ? known.Message : "Подключение не завершено. Проверь файлы Desktop OAuth, права доступа и сеть; секретные ответы не выводятся.");
    return 1;
}
