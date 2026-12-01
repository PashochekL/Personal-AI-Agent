using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiAgent.Api;
using AiAgent.Shared;
using Npgsql;

var checks = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL: " + name); checks++; Console.WriteLine("PASS: " + name); }
async Task Reject(Func<Task> action, string message) { try { await action(); } catch (AgentError e) { Check(e.Message == message, message); return; } throw new Exception("Accepted: " + message); }
var price = new ModelPrice(2m, 4m);
Check(price.Estimate(1000, 500) == .004m, "input/output price calculation");
Check(new ModelPrice(.01m, 0).Estimate(1, 0) == .00000001m, "small charges retain precision");
Check(BudgetSettings.FromEnvironment(_ => null).MonthlyUsd is null, "budget disabled explicitly by absence");
foreach (var value in new[] { "-1", "NaN", "1000001", "private-secret" })
{
    try { BudgetSettings.FromEnvironment(key => key == "DAMIR_BUDGET_USD" ? value : null); throw new Exception("accepted invalid budget"); }
    catch (ArgumentException e) { Check(!e.Message.Contains(value), "invalid budget sanitized"); }
}
if (Environment.GetEnvironmentVariable("DAMIR_BACKEND_TEST_DATABASE_URL") is not { Length: > 0 } connection)
{ Console.WriteLine($"Budget unit checks passed: {checks}; SKIP PostgreSQL (use tests/Lab1/run-integration.sh)"); return; }
await using var database = NpgsqlDataSource.Create(connection);
var clock = new Clock();
MemoryScope Scope() => new() { OwnerId = "budget-test", ProjectId = Guid.NewGuid().ToString("N") };
var settings = new BudgetSettings(.0015m, new Dictionary<string, ModelPrice> { ["test"] = new(1, 1), ["free-local"] = new(0, 0) }, 1024, 16);
var scope = Scope(); var budget = new GatewayBudget(database, scope, settings, clock); await budget.InitializeAsync();
var reservations = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
{ try { return await budget.ReserveAsync("test", false, default); } catch (AgentError) { return null; } }));
Check(reservations.Count(r => r is not null) == 1, "concurrent calls cannot overspend shared budget");
var first = reservations.Single(r => r is not null)!;
Check((await budget.SnapshotAsync(default)).ReservedUsd == .00104m, "full conservative reservation persisted");
await budget.SettleAsync(first, 100, 200, "completed", default);
var snapshot = await budget.SnapshotAsync(default);
Check(snapshot.EstimatedUsd == .0003m && snapshot.ReservedUsd == 0 && snapshot.Models.Single().InputTokens == 100, "settlement records usage and releases remainder");
await budget.SettleAsync(first, 999, 999, "completed", default);
Check((await budget.SnapshotAsync(default)).EstimatedUsd == .0003m, "settlement cannot charge twice");
var second = await budget.ReserveAsync("test", false, default);
await budget.SettleAsync(second, null, null, "provider_error", default);
Check((await budget.SnapshotAsync(default)).UnknownCostCalls == 1, "provider errors keep a visible reservation");
var restarted = new GatewayBudget(database, scope, settings, clock);
await Reject(async () => await restarted.ReserveAsync("test", false, default), "LLM budget exceeded");
Check((await new GatewayBudget(database, Scope(), settings, clock).SnapshotAsync(default)).Models.Length == 0, "owner/project spending isolated");
await Reject(async () => await budget.ReserveAsync("unpriced", false, default), "LLM budget configuration missing");
clock.Now = clock.Now.AddMonths(1);
Check((await budget.SnapshotAsync(default)).Models.Length == 0, "UTC monthly reset without deleting history");
await budget.ReserveAsync("test", false, default);
var disabledScope = Scope();
var disabled = new GatewayBudget(database, disabledScope, settings with { MonthlyUsd = null }, clock);
var unknown = await disabled.ReserveAsync("unpriced", false, default);
await disabled.SettleAsync(unknown, 10, 5, "completed", default);
Check((await disabled.SnapshotAsync(default)).UnknownCostCalls == 1 && (await disabled.SnapshotAsync(default)).EstimatedUsd == 0, "unknown price not represented as a confirmed zero");
await Reject(async () => await new GatewayBudget(database, disabledScope, settings, clock).ReserveAsync("test", false, default), "LLM budget exceeded");

var bill = new GatewayBudget(database, Scope(), settings with { MonthlyUsd = 1 }, clock);
var calls = 0; var httpStatus = HttpStatusCode.OK; var missing = false; var throwNetwork = false;
using var http = new HttpClient(new BudgetedGatewayHandler(bill, new Uri("http://gateway.test"), new Handler(async (r, ct) =>
{
    calls++;
    if (throwNetwork) throw new HttpRequestException("synthetic-secret-provider-error");
    using var body = JsonDocument.Parse(await r.Content!.ReadAsStringAsync(ct));
    var embedding = r.RequestUri!.AbsolutePath.EndsWith("embeddings");
    if (!embedding) Check(body.RootElement.GetProperty("max_output_tokens").GetInt32() == 16, "gateway output bounded before request");
    var result = missing ? "{}" : embedding ? "{\"usage\":{\"prompt_tokens\":10}}" : "{\"usage\":{\"input_tokens\":10,\"output_tokens\":5}}";
    return new(httpStatus) { Content = new StringContent(result) };
})));
async Task Call(string model = "test", bool embedding = false, string input = "hello")
{ using var r = await http.PostAsJsonAsync("http://gateway.test/v1/" + (embedding ? "embeddings" : "responses"), new { model, input }); }
await Call(); await Call(embedding: true);
snapshot = await bill.SnapshotAsync(default);
Check(snapshot.EstimatedUsd == .000025m && snapshot.Models.Single().Calls == 2, "responses and embeddings both billed");
missing = true; await Call(); missing = false;
httpStatus = HttpStatusCode.ServiceUnavailable; await Call(); httpStatus = HttpStatusCode.OK;
throwNetwork = true; try { await Call(); } catch (HttpRequestException) { } throwNetwork = false;
snapshot = await bill.SnapshotAsync(default);
Check(snapshot.UnknownCostCalls == 3 && snapshot.ReservedUsd == 3 * .00104m && calls == 5, "missing usage, provider error and lost response retained without retry");
var callsBefore = calls;
await Reject(async () => await Call(input: new string('x', 2048)), "LLM budget input limit exceeded");
await Reject(async () => await Call(model: "unpriced"), "LLM budget configuration missing");
Check(calls == callsBefore, "rejected requests never reach provider");
using var blocked = new HttpClient(new BudgetedGatewayHandler(new GatewayBudget(database, Scope(), settings with { MonthlyUsd = 0 }, clock), new Uri("http://gateway.test"), new Handler((_, _) => throw new Exception("must not send"))));
await Reject(async () => { using var r = await blocked.PostAsJsonAsync("http://gateway.test/v1/responses", new { model = "test", input = "x" }); }, "LLM budget exceeded");
await Reject(async () => { using var r = await http.GetAsync("http://provider.test/v1/models"); }, "LLM budget configuration missing");
var overrunBudget = new GatewayBudget(database, Scope(), settings with { MonthlyUsd = 10 }, clock);
var overrun = await overrunBudget.ReserveAsync("test", false, default);
await overrunBudget.SettleAsync(overrun, 100_000, 10, "completed", default);
await Reject(async () => await overrunBudget.ReserveAsync("test", false, default), "LLM budget exceeded");
Console.WriteLine($"Budget checks passed: {checks}");

sealed class Clock : TimeProvider { public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero); public override DateTimeOffset GetUtcNow() => Now; }
sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{ protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken); }
