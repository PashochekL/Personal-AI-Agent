using System.Net;
using System.Text.Json;
using AiAgent.Integrations;
using AiAgent.Shared;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

var checks = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL: " + name); checks++; Console.WriteLine("PASS: " + name); }
async Task Reject(Func<Task> action, string name) { try { await action(); } catch (IntegrationException) { Check(true, name); return; } throw new Exception("Accepted: " + name); }
var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
var start = DateTimeOffset.Parse("2026-12-01T00:00:00+03:00"); var end = start.AddDays(30);
var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/timetable.ics"));
var events = ExternalCalendar.Parse(fixture, start, end, zone);
Check(events.Count == 5, "ICS recurrence, exclusion, override and cancellation");
Check(events.Count(e => e.Start == start.AddHours(17)) == 2, "simultaneous independent events retained");
Check(events.Single(e => e.Summary == "Moved lesson").Start == start.AddDays(14).AddHours(19), "RECURRENCE-ID replaces original");
Check(events.Single(e => e.AllDay).Start == start.AddDays(1) && events.Single(e => e.AllDay).End == start.AddDays(3), "all-day end exclusive in configured zone");
Check(events.Zip(events.Skip(1)).All(p => p.First.Start <= p.Second.Start), "events ordered");
Check(ExternalCalendar.Parse(fixture, start.AddDays(6), start.AddDays(7), zone).Count == 0, "empty interval");
string Ics(string body) => "BEGIN:VCALENDAR\nVERSION:2.0\nBEGIN:VEVENT\nUID:test\n" + body + "\nEND:VEVENT\nEND:VCALENDAR";
Check(ExternalCalendar.Parse(Ics("DTSTART:20261201T170000\nDTEND:20261201T180000\nSUMMARY:Floating"), start, end, zone).Single().Start == start.AddHours(17), "floating timezone independent of host");
var dst = ExternalCalendar.Parse(Ics("DTSTART;TZID=Europe/Berlin:20260328T090000\nDTEND;TZID=Europe/Berlin:20260328T100000\nRRULE:FREQ=DAILY;COUNT=3"), DateTimeOffset.Parse("2026-03-28T00:00Z"), DateTimeOffset.Parse("2026-04-01T00:00Z"), zone);
Check(dst[0].Start.Hour == 8 && dst[1].Start.Hour == 7, "daily recurrence preserves wall-clock hour over DST");
Check(ExternalCalendar.Parse(Ics("DTSTART:20261101T000000Z\nDTEND:20261202T000000Z"), start, end, zone).Count == 1, "long event beginning before query remains visible");
await Reject(() => Task.FromResult(ExternalCalendar.Parse("invalid", start, end, zone)), "malformed ICS rejected");
await Reject(() => Task.FromResult(ExternalCalendar.Parse(Ics("DTSTART:20261201T170000Z\nRRULE:FREQ=SECONDLY"), start, end, zone)), "unbounded high-frequency recurrence rejected");
await Reject(() => Task.FromResult(ExternalCalendar.Parse(Ics("DTSTART;TZID=Unknown/Zone:20261201T170000"), start, end, zone)), "unknown timezone rejected");
foreach (var ip in new[] { "127.0.0.1", "::1", "10.0.0.1", "172.17.0.1", "192.168.1.1", "169.254.169.254", "::ffff:127.0.0.1", "fc00::1", "100.64.0.1" }) Check(!PublicHttp.IsPublic(IPAddress.Parse(ip)), "private source blocked: " + ip);
Check(PublicHttp.IsPublic(IPAddress.Parse("8.8.8.8")), "public source allowed");

var proof = OAuthProof.Create();
Check(proof.Matches(proof.State) && !proof.Matches("other") && !proof.Matches(null), "OAuth CSRF state verified");
Check(proof.Verifier.Length == 43 && proof.Challenge.Length == 43 && proof.Verifier != proof.Challenge && proof.State != OAuthProof.Create().State, "PKCE S256 and fresh randomness");
Check(proof.AuthorizationUrl("client", "http://127.0.0.1:1234/oauth/callback").Contains("code_challenge_method=S256"), "OAuth authorization uses PKCE");
using (var exchange = new HttpClient(new Handler(async (r, ct) =>
{
    var form = await r.Content!.ReadAsStringAsync(ct);
    Check(r.RequestUri!.ToString() == "https://oauth2.googleapis.com/token" && form.Contains("code_verifier=" + proof.Verifier) && form.Contains("grant_type=authorization_code"), "OAuth code exchange uses official token endpoint and verifier");
    return Reply("{\"refresh_token\":\"synthetic-refresh\"}");
}))) Check(await proof.ExchangeAsync(exchange, "client", "secret", "http://127.0.0.1:1234/oauth/callback", "code", default) == "synthetic-refresh", "OAuth exchange returns refresh token only");
var scope = new MemoryScope { OwnerId = "synthetic", ProjectId = "calendar-test" };
var auth = new GoogleAuthorization { ClientId = "client", ClientSecret = "synthetic-secret", RefreshToken = "synthetic-refresh", CalendarId = "test@calendar", OwnerId = scope.OwnerId, ProjectId = scope.ProjectId };
var calls = new List<(string Method, string Path, string Body, string? Etag)>();
var tokenCalls = 0; var eventCalls = 0; var status = HttpStatusCode.OK; var guests = false;
string Event() => "{\"id\":\"event123\",\"etag\":\"\\\"v1\\\"\",\"summary\":\"Test\",\"start\":{\"dateTime\":\"2026-12-01T14:00:00Z\"},\"end\":{\"dateTime\":\"2026-12-01T15:00:00Z\"}" + (guests ? ",\"attendees\":[{\"email\":\"synthetic-private\"}]" : "") + "}";
using var http = new HttpClient(new Handler(async (r, ct) =>
{
    var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
    calls.Add((r.Method.Method, r.RequestUri!.PathAndQuery, body, r.Headers.TryGetValues("If-Match", out var tags) ? tags.Single() : null));
    if (r.RequestUri.Host == "oauth2.googleapis.com") { tokenCalls++; return Reply("{\"access_token\":\"synthetic-access\",\"expires_in\":3600,\"refresh_token\":\"synthetic-refresh\"}"); }
    Check(r.RequestUri.Host == "www.googleapis.com" && r.Headers.Authorization?.Parameter == "synthetic-access", "only official Calendar endpoint with refreshed bearer");
    eventCalls++;
    if (status != HttpStatusCode.OK) return new(status) { Content = new StringContent("synthetic-secret provider error") };
    if (r.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
    return Reply(r.RequestUri.AbsolutePath.EndsWith("/events") && r.Method == HttpMethod.Get ? "{\"items\":[" + Event() + "],\"nextPageToken\":\"page2\"}" : Event());
}));
var calendar = new GoogleCalendar(http, auth, scope, TimeProvider.System);
var tools = calendar.Tools().ToDictionary(t => t.Name);
async Task<ToolResult> Run(string name, string args) => await tools[name].ExecuteAsync(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(args)!);
var listed = await Run("calendar.list_events", "{\"start\":\"2026-12-01T00:00:00Z\",\"end\":\"2026-12-02T00:00:00Z\"}");
Check(listed.Success && listed.Content.Contains("page2") && calls.Last().Path.Contains("singleEvents=true"), "Google list recurrence pagination");
Check(!(await Run("calendar.list_events", "{\"start\":\"2026-12-01T00:00:00\",\"end\":\"2026-12-02T00:00:00Z\"}")).Success, "ambiguous timestamp rejected");
Check(!(await Run("calendar.list_events", "{\"start\":\"2026-12-01Z\",\"end\":\"2026-12-02T00:00:00Z\"}")).Success, "date-only input cannot masquerade as RFC3339 timestamp");
var create = "{\"summary\":\"Test\",\"start\":\"2026-12-01T17:00:00+03:00\",\"end\":\"2026-12-01T18:00:00+03:00\",\"request_id\":\"0123456789abcdef0123456789abcdef\"}";
Check((await Run("calendar.create_event", create)).Success && calls.Last().Method == "POST" && calls.Last().Body.Contains("0123456789abcdef"), "create forwards stable event id");
Check((await Run("calendar.update_event", "{\"id\":\"event123\",\"etag\":\"\\\"v1\\\"\",\"summary\":\"New\"}")).Success && calls.Last().Etag == "\"v1\"", "patch protected by If-Match");
guests = true;
Check(!(await Run("calendar.update_event", "{\"id\":\"event123\",\"etag\":\"\\\"v1\\\"\",\"summary\":\"New\"}")).Success, "guest meeting cannot notify others");
guests = false;
Check((await Run("calendar.delete_event", "{\"id\":\"event123\"}")).Content.Contains("confirmation_required") && calls.All(c => c.Method != "DELETE"), "tool deletion only previews");
await calendar.DeleteConfirmedAsync("event123", "\"v1\"", default);
Check(calls.Last().Method == "DELETE" && calls.Last().Etag == "\"v1\"", "confirmed deletion is conditional");
Check(tokenCalls == 1, "refresh token cached across calls");
var tokenClock = new TokenClock(); var refreshes = 0;
using (var refreshHttp = new HttpClient(new Handler((_, _) => { refreshes++; return Task.FromResult(Reply("{\"access_token\":\"synthetic\",\"expires_in\":120}")); })))
{
    var provider = new GoogleAccessToken(refreshHttp, auth, tokenClock);
    await provider.GetAsync(default); await provider.GetAsync(default); tokenClock.Now = tokenClock.Now.AddMinutes(2); await provider.GetAsync(default);
    Check(refreshes == 2, "expired OAuth token refreshed with controlled time");
}
using (var deniedHttp = new HttpClient(new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("private-token-body") }))))
    await Reject(async () => await new GoogleAccessToken(deniedHttp, auth, tokenClock).GetAsync(default), "revoked refresh token fails safely");
foreach (var failure in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.PreconditionFailed, HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError })
{
    status = failure;
    var failed = await Run("calendar.list_events", "{\"start\":\"2026-12-01T00:00:00Z\",\"end\":\"2026-12-02T00:00:00Z\"}");
    Check(!failed.Success && !failed.Error!.Contains("synthetic-secret"), "Google failure sanitized: " + failure);
}
var other = new GoogleCalendar(http, auth, new MemoryScope { OwnerId = "other", ProjectId = scope.ProjectId }, TimeProvider.System);
var before = eventCalls;
await Reject(async () => await other.ListAsync(start, end, null, default), "cross-owner calendar refused");
Check(eventCalls == before, "scope rejection before HTTP");
Check(!(await Run("calendar.create_event", create[..^1] + ",\"attendees\":[]}")).Success, "extra parameters rejected");

// Real local HTTP integration: the test handler maps the configured public test URI to loopback.
var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
await using var server = builder.Build(); server.MapGet("/schedule.ics", () => Results.Text(fixture, "text/calendar")); server.MapGet("/broken.ics", () => Results.Text("broken"));
await server.StartAsync();
var address = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
using var wire = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
using var mapped = new HttpClient(new Handler(async (r, ct) => await wire.GetAsync(address + r.RequestUri!.AbsolutePath, ct)));
var external = new ExternalCalendar(mapped, new Uri("https://schedule.example/schedule.ics"), zone);
Check(JsonSerializer.Serialize(await external.ListAsync(start, end, default)).Contains("Algorithms"), "ICS fetched over real local HTTP and parsed");
await Reject(async () => await new ExternalCalendar(mapped, new Uri("https://schedule.example/broken.ics"), zone).ListAsync(start, end, default), "malformed downloaded calendar rejected");
await server.StopAsync();
var fileRoot = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "damir-oauth-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fileRoot);
try
{
    var workspace = Path.Combine(fileRoot, "workspace"); Directory.CreateDirectory(workspace);
    await Reject(() => Task.FromResult(OAuthFiles.OutsideWorkspace(Path.Combine(workspace, "token.json"), workspace)), "OAuth tokens cannot be placed in workspace");
    var git = Path.Combine(fileRoot, ".git"); Directory.CreateDirectory(git);
    try { await Reject(() => Task.FromResult(OAuthFiles.OutsideWorkspace(Path.Combine(fileRoot, "token.json"), workspace)), "OAuth token outside workspace still cannot be stored in a Git repository"); }
    finally { Directory.Delete(git); }
    if (!OperatingSystem.IsWindows())
    {
        var link = Path.Combine(fileRoot, "alias"); Directory.CreateSymbolicLink(link, workspace);
        try { await Reject(() => Task.FromResult(OAuthFiles.OutsideWorkspace(Path.Combine(link, "token.json"), workspace)), "parent symlink cannot bypass OAuth workspace boundary"); }
        finally { Directory.Delete(link); }
        var secret = Path.Combine(fileRoot, "test.json"); File.WriteAllText(secret, "synthetic");
        try
        {
            File.SetUnixFileMode(secret, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            await Reject(() => { OAuthFiles.RequirePrivate(secret); return Task.CompletedTask; }, "readable-by-group OAuth token rejected");
            File.SetUnixFileMode(secret, UnixFileMode.UserRead | UnixFileMode.UserWrite); OAuthFiles.RequirePrivate(secret); Check(true, "private OAuth file accepted");
        }
        finally { File.Delete(secret); }
    }
    Directory.Delete(workspace);
}
finally { Directory.Delete(fileRoot); }
await ShoppingChecks.Run(Check, args.Contains("--live-legacy-shopping"));
await RussianShoppingChecks.Run(Check, args.Contains("--live-shopping"));
await ApiShShoppingChecks.Run(Check, args.Contains("--live-apish-shopping"));
await InTimeChecks.Run(Check, args.Contains("--live-tsu"));
if (args.Contains("--live-web"))
{
    using var liveWeb = IntegrationHttp.CreateClient();
    var found = await new SearchProvider(liveWeb).SearchAsync("site:dotnet.microsoft.com .NET", default);
    Check(found.Results.Count > 0 && found.Results.All(r => r.Url.StartsWith("http")), "LIVE Bing RSS search returns sourced results");
}
if (args.Contains("--live-ics"))
{
    using var liveIcs = PublicHttp.CreateClient();
    var result = await new ExternalCalendar(liveIcs, new Uri("https://www.gov.uk/bank-holidays/england-and-wales.ics"), TimeZoneInfo.Utc).ListAsync(DateTimeOffset.Parse("2026-12-01T00:00Z"), DateTimeOffset.Parse("2027-01-02T00:00Z"), default);
    Check(JsonSerializer.SerializeToElement(result).GetProperty("events").GetArrayLength() > 0, "LIVE public GOV.UK ICS downloaded and parsed");
}
Console.WriteLine($"Integration checks passed: {checks}");

static HttpResponseMessage Reply(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{ protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
sealed class TokenClock : TimeProvider { public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
