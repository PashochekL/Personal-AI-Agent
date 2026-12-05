using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiAgent.Shared;

namespace AiAgent.Integrations;

public sealed class IntegrationException(string message) : Exception(message);

public sealed class IntegrationTool(string name, string description, string schema,
    Func<ToolArguments, CancellationToken, Task<object>> execute) : ITool
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public string Name => name;
    public string Description => description;
    public IReadOnlyDictionary<string, JsonElement> Parameters { get; } = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(schema)!;
    public async Task<ToolResult> ExecuteAsync(IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var properties = Parameters["properties"];
            if (arguments.Keys.Any(k => !properties.TryGetProperty(k, out _))) throw new IntegrationException("Неизвестный аргумент инструмента.");
            return new ToolResult { Success = true, Content = JsonSerializer.Serialize(await execute(new(arguments), cancellationToken), Json) };
        }
        catch (IntegrationException e) { return new() { Success = false, Content = "", Error = e.Message }; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or ArgumentException or FormatException or InvalidOperationException or KeyNotFoundException or OperationCanceledException or OverflowException)
        { return new() { Success = false, Content = "", Error = "Не удалось выполнить интеграцию. Проверь параметры и подключение. Результат записи может быть неизвестен; проверь список перед повтором." }; }
    }
}

public sealed class ToolArguments(IReadOnlyDictionary<string, JsonElement> values)
{
    public bool Has(string key) => values.ContainsKey(key);
    public string? Optional(string key, int max = 1024) => !values.TryGetValue(key, out var value) ? null : value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) && text.Length <= max && !text.Any(c => char.IsControl(c) && c is not '\n' and not '\t')
        ? text : throw new IntegrationException("Некорректный аргумент: " + key);
    public string Required(string key, int max = 1024) => Optional(key, max) ?? throw new IntegrationException("Обязательный аргумент: " + key);
    public DateTimeOffset Instant(string key)
    {
        var text = Required(key, 40);
        if (!Regex.IsMatch(text, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant) ||
            !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
            throw new IntegrationException("Нужна полная дата RFC3339 со смещением UTC: " + key);
        return instant.ToUniversalTime();
    }
    public (DateTimeOffset Start, DateTimeOffset End) Range()
    {
        var start = Instant("start"); var end = Instant("end");
        if (end <= start || end - start > TimeSpan.FromDays(93)) throw new IntegrationException("Интервал должен быть положительным и не больше 93 дней.");
        return (start, end);
    }
}

public static class IntegrationHttp
{
    public static HttpClient CreateClient() => new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    public static async Task<string> ReadAsync(HttpResponseMessage response, CancellationToken ct, int limit = 2_000_000)
    {
        if (response.Content.Headers.ContentLength > limit) throw new IntegrationException("Ответ сервиса слишком большой.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream(); var bytes = new byte[8192]; int read;
        while ((read = await stream.ReadAsync(bytes, ct)) > 0)
        {
            if (buffer.Length + read > limit) throw new IntegrationException("Ответ сервиса слишком большой.");
            buffer.Write(bytes, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }
}
