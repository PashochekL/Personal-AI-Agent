using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiAgent.Shared;
using AiAgent.Observability;
using Npgsql;

namespace AiAgent.Api;

public sealed record ModelPrice(decimal InputPerMillion, decimal OutputPerMillion)
{
    public decimal Estimate(long input, long output) => decimal.Round((input * InputPerMillion + output * OutputPerMillion) / 1_000_000m, 12, MidpointRounding.ToPositiveInfinity);
}
public sealed record BudgetSettings(decimal? MonthlyUsd, IReadOnlyDictionary<string, ModelPrice> Prices, int MaxInput = 131072, int MaxOutput = 4096)
{
    public static BudgetSettings FromEnvironment(Func<string, string?>? get = null)
    {
        get ??= Environment.GetEnvironmentVariable;
        try
        {
            var value = get("DAMIR_BUDGET_USD");
            decimal? budget = string.IsNullOrWhiteSpace(value) ? null : decimal.Parse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            if (budget is < 0 or > 1_000_000) throw new FormatException();
            var prices = new Dictionary<string, ModelPrice>(StringComparer.Ordinal);
            using var json = JsonDocument.Parse(get("DAMIR_MODEL_PRICES_JSON") is { Length: > 0 } priceText ? priceText : "{}");
            foreach (var item in json.RootElement.EnumerateObject())
            {
                if (item.Name.Length is < 1 or > 256 || item.Name.Any(char.IsControl)) throw new FormatException();
                var price = new ModelPrice(item.Value.GetProperty("input_per_million").GetDecimal(), item.Value.GetProperty("output_per_million").GetDecimal());
                if (price.InputPerMillion is < 0 or > 10000 || price.OutputPerMillion is < 0 or > 10000) throw new FormatException();
                prices.Add(item.Name, price);
            }
            var input = int.Parse(get("DAMIR_BUDGET_MAX_INPUT") ?? "131072", CultureInfo.InvariantCulture);
            var output = int.Parse(get("DAMIR_BUDGET_MAX_OUTPUT") ?? "4096", CultureInfo.InvariantCulture);
            if (input is < 1024 or > 2_000_000 || output is < 16 or > 131072) throw new FormatException();
            return new(budget, prices, input, output);
        }
        catch (Exception e) when (e is FormatException or OverflowException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        { throw new ArgumentException("Invalid monetary budget/pricing configuration; see docs/BUDGETS.md."); }
    }
}

public sealed record SpendingRow(string Model, long Calls, long InputTokens, long OutputTokens, decimal EstimatedUsd, decimal ReservedUsd, long UnknownCostCalls);
public sealed record SpendingSnapshot(string PeriodUtc, decimal? BudgetUsd, decimal EstimatedUsd, decimal ReservedUsd, long UnknownCostCalls, SpendingRow[] Models);
public sealed record BudgetReservation(Guid Id, ModelPrice? Price, decimal? Amount, string Model = "", string Kind = "");

/// <summary>Append-only call ledger. Crashes/timeouts retain reservations; no optimistic refund.</summary>
public sealed class GatewayBudget(NpgsqlDataSource database, MemoryScope scope, BudgetSettings settings, TimeProvider clock)
{
    private readonly string _scope = JsonSerializer.Serialize(new[] { scope.OwnerId, scope.ProjectId });
    public BudgetSettings Settings => settings;
    private string Period => clock.GetUtcNow().ToString("yyyy-MM", CultureInfo.InvariantCulture);
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var command = database.CreateCommand("""
            CREATE TABLE IF NOT EXISTS damir_gateway_spending(
              id uuid PRIMARY KEY, scope text NOT NULL, period text NOT NULL, model text NOT NULL,
              kind text NOT NULL, created_at timestamptz NOT NULL DEFAULT now(), trace_id text,
              reserved_usd numeric(24,12), estimated_usd numeric(24,12),
              input_tokens bigint, output_tokens bigint, status text NOT NULL DEFAULT 'reserved');
            CREATE INDEX IF NOT EXISTS damir_gateway_spending_scope_period ON damir_gateway_spending(scope,period);
            """);
        await command.ExecuteNonQueryAsync(ct);
    }
    public async Task<BudgetReservation> ReserveAsync(string model, bool embedding, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Length > 256 || model.Any(char.IsControl)) throw new AgentError("LLM budget configuration missing");
        settings.Prices.TryGetValue(model, out var price);
        if (settings.MonthlyUsd is not null && price is null) throw new AgentError("LLM budget configuration missing");
        var amount = settings.MonthlyUsd is null ? null : price?.Estimate(settings.MaxInput, embedding ? 0 : settings.MaxOutput);
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var period = Period;
        await using (var mutex = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 123))", connection, transaction))
        { mutex.Parameters.AddWithValue(_scope + period); await mutex.ExecuteNonQueryAsync(ct); }
        if (settings.MonthlyUsd is { } limit)
        {
            await using var sum = new NpgsqlCommand("SELECT COALESCE(sum(COALESCE(estimated_usd,reserved_usd)),0), count(*) FILTER(WHERE (estimated_usd IS NULL AND reserved_usd IS NULL) OR status='overrun') FROM damir_gateway_spending WHERE scope=$1 AND period=$2", connection, transaction);
            sum.Parameters.AddWithValue(_scope); sum.Parameters.AddWithValue(period);
            await using var rows = await sum.ExecuteReaderAsync(ct); await rows.ReadAsync(ct);
            if (rows.GetInt64(1) > 0 || rows.GetDecimal(0) + amount > limit) throw new AgentError("LLM budget exceeded");
        }
        var id = Guid.NewGuid();
        await using var insert = new NpgsqlCommand("INSERT INTO damir_gateway_spending(id,scope,period,model,kind,trace_id,reserved_usd) VALUES($1,$2,$3,$4,$5,$6,$7)", connection, transaction);
        insert.Parameters.AddWithValue(id); insert.Parameters.AddWithValue(_scope); insert.Parameters.AddWithValue(period); insert.Parameters.AddWithValue(model);
        insert.Parameters.AddWithValue(embedding ? "embedding" : "response"); insert.Parameters.AddWithValue(Activity.Current?.TraceId.ToString() ?? "");
        insert.Parameters.Add(new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Numeric, Value = (object?)amount ?? DBNull.Value });
        await insert.ExecuteNonQueryAsync(ct); await transaction.CommitAsync(ct);
        return new(id, price, amount, model, embedding ? "embedding" : "response");
    }
    public async Task SettleAsync(BudgetReservation reservation, long? input, long? output, string status, CancellationToken ct)
    {
        var valid = input is >= 0 and <= int.MaxValue && output is >= 0 and <= int.MaxValue;
        var cost = valid ? reservation.Price?.Estimate(input!.Value, output!.Value) : null;
        if (cost > reservation.Amount) status = "overrun";
        await using var command = database.CreateCommand("UPDATE damir_gateway_spending SET input_tokens=$2,output_tokens=$3,estimated_usd=$4,status=$5 WHERE id=$1 AND scope=$6 AND status='reserved'");
        command.Parameters.AddWithValue(reservation.Id);
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint, Value = valid ? input!.Value : DBNull.Value });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint, Value = valid ? output!.Value : DBNull.Value });
        command.Parameters.Add(new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Numeric, Value = (object?)cost ?? DBNull.Value });
        command.Parameters.AddWithValue(status); command.Parameters.AddWithValue(_scope);
        await command.ExecuteNonQueryAsync(ct);
        AgentTelemetry.RecordCost(reservation.Model, reservation.Kind, status, cost, reservation.Amount);
        Activity.Current?.SetTag("damir.cost.estimated_usd", cost is null ? null : (double?)cost);
        Activity.Current?.SetTag("damir.cost.status", status);
        Activity.Current?.SetTag("gen_ai.usage.input_tokens", valid ? input : null);
        Activity.Current?.SetTag("gen_ai.usage.output_tokens", valid ? output : null);
    }
    public async Task<SpendingSnapshot> SnapshotAsync(CancellationToken ct)
    {
        var period = Period;
        await using var command = database.CreateCommand("""
            SELECT model,count(*),COALESCE(sum(input_tokens),0)::bigint,COALESCE(sum(output_tokens),0)::bigint,
              COALESCE(sum(estimated_usd),0),COALESCE(sum(reserved_usd) FILTER(WHERE estimated_usd IS NULL),0),
              count(*) FILTER(WHERE estimated_usd IS NULL)
            FROM damir_gateway_spending WHERE scope=$1 AND period=$2 GROUP BY model ORDER BY model
            """);
        command.Parameters.AddWithValue(_scope); command.Parameters.AddWithValue(period);
        var result = new List<SpendingRow>();
        await using var rows = await command.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct)) result.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3), rows.GetDecimal(4), rows.GetDecimal(5), rows.GetInt64(6)));
        return new(period, settings.MonthlyUsd, result.Sum(r => r.EstimatedUsd), result.Sum(r => r.ReservedUsd), result.Sum(r => r.UnknownCostCalls), result.ToArray());
    }
}

/// <summary>One handler for Responses, compaction and embedding calls; never retries a billable request.</summary>
public sealed class BudgetedGatewayHandler(GatewayBudget budget, Uri gateway, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is null || request.RequestUri.GetLeftPart(UriPartial.Authority) != gateway.GetLeftPart(UriPartial.Authority))
            throw new AgentError("LLM budget configuration missing");
        var path = request.RequestUri.AbsolutePath;
        var embedding = path.EndsWith("/embeddings", StringComparison.Ordinal);
        if (request.Method != HttpMethod.Post || !embedding && !path.EndsWith("/responses", StringComparison.Ordinal)) return await base.SendAsync(request, ct);
        var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
        var payload = JsonNode.Parse(bytes)!.AsObject();
        var model = payload["model"]!.GetValue<string>();
        if (budget.Settings.MonthlyUsd is not null)
        {
            // Conservatively bound serialized input bytes as well as output tokens. Rates are configured upper estimates.
            if (bytes.Length > budget.Settings.MaxInput) throw new AgentError("LLM budget input limit exceeded");
            if (!embedding)
            {
                payload["max_output_tokens"] = budget.Settings.MaxOutput;
                var old = request.Content; request.Content = JsonContent.Create(payload); old.Dispose();
            }
        }
        using var activity = AgentTelemetry.Source.StartActivity(embedding ? "gateway.embedding" : "gateway.billing");
        activity?.SetTag("gen_ai.request.model", model);
        activity?.SetTag("gen_ai.operation.name", embedding ? "embeddings" : "responses");
        BudgetReservation reservation;
        try { reservation = await budget.ReserveAsync(model, embedding, ct); }
        catch (NpgsqlException) { throw new AgentError("LLM budget store unavailable"); }
        HttpResponseMessage? response = null;
        long? input = null; long? output = null; var status = "unknown";
        try
        {
            response = await base.SendAsync(request, ct);
            status = response.IsSuccessStatusCode ? "missing_usage" : "provider_error";
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                    if (document.RootElement.TryGetProperty("usage", out var usage))
                    {
                        if (usage.TryGetProperty(embedding ? "prompt_tokens" : "input_tokens", out var i) && i.TryGetInt64(out var n) && n >= 0) input = n;
                        if (embedding) output = 0;
                        else if (usage.TryGetProperty("output_tokens", out var o) && o.TryGetInt64(out var n2) && n2 >= 0) output = n2;
                        if (input is not null && output is not null) status = "completed";
                    }
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException) { }
            }
            return response;
        }
        catch { response?.Dispose(); activity?.SetStatus(ActivityStatusCode.Error); throw; }
        finally
        {
            // Caller cancellation must not erase a possibly billed call. A failed settlement keeps the full DB reservation.
            using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await budget.SettleAsync(reservation, input, output, status, settle.Token); }
            catch (Exception e) when (e is NpgsqlException or OperationCanceledException or TimeoutException)
            { activity?.SetTag("damir.cost.status", "settlement_failed_reserved"); }
        }
    }
}
