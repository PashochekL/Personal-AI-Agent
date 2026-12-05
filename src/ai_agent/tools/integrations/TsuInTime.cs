using System.Globalization;
using System.Text.Json;

namespace AiAgent.Integrations;

public sealed record TimetableWindow(DateTimeOffset Start, DateTimeOffset End);

/// <summary>Public, read-only InTime API. No login, browser, or background subscription.</summary>
public sealed class TsuInTime(HttpClient http, Uri source)
{
    public static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tomsk");
    public static bool IsSource(Uri uri) => uri.Host.Equals("intime.tsu.ru", StringComparison.OrdinalIgnoreCase);

    public async Task<object> ListAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        if (end <= start || end - start > TimeSpan.FromDays(93) || start.Year < 2000 || end.Year > 2100)
            throw new IntegrationException("Интервал InTime: не больше 93 дней в пределах 2000–2100.");
        var parts = source.AbsolutePath.Trim('/').Split('/');
        if (parts.Length != 4 || parts[0] != "schedule" || parts[1] != "group" ||
            !Guid.TryParseExact(parts[2], "D", out _) || !Guid.TryParseExact(parts[3], "D", out var group) || source.Query.Length != 0)
            throw new IntegrationException("Для InTime нужна ссылка https://intime.tsu.ru/schedule/group/ID-факультета/ID-группы.");
        var firstDay = TimeZoneInfo.ConvertTime(start, Zone).Date;
        var lastDay = TimeZoneInfo.ConvertTime(end.AddTicks(-1), Zone).Date;
        var events = new Dictionary<string, ExternalEvent>(StringComparer.Ordinal);
        // API boundaries are inclusive calendar dates, not RFC3339 timestamps.
        for (var day = firstDay; day <= lastDay; day = day.AddDays(7))
        {
            var until = day.AddDays(6) < lastDay ? day.AddDays(6) : lastDay;
            var url = $"https://intime.tsu.ru/api/web/v2/schedule/week?groupIds={group:D}&dateFrom={day:yyyy-MM-dd}&dateTo={until:yyyy-MM-dd}";
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) throw new IntegrationException($"InTime недоступен (HTTP {(int)response.StatusCode}). Расписание не подтверждено.");
            foreach (var ev in Parse(await IntegrationHttp.ReadAsync(response, ct), start, end))
                events.TryAdd(ev.Id!, ev);
            if (events.Count > 500) throw new IntegrationException("Больше 500 пар; сузь интервал InTime.");
        }
        var ordered = events.Values.OrderBy(e => e.Start).ThenBy(e => e.Id, StringComparer.Ordinal).ToArray();
        return new { events = ordered, free_windows = Windows(ordered), source = source.AbsoluteUri, time_zone = Zone.Id,
            checked_at = DateTimeOffset.UtcNow,
            note = "Вся группа, включая подгруппы и параллельные пары. Окна рассчитаны для объединения занятий всей группы; личные окна зависят от подгруппы. Перед напоминанием перечитай выбранную пару; изменения расписания автоматически не отслеживаются." };
    }

    public static IReadOnlyList<ExternalEvent> Parse(string json, DateTimeOffset start, DateTimeOffset end)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var grid = doc.RootElement.GetProperty("grid");
        if (grid.ValueKind != JsonValueKind.Array || grid.GetArrayLength() > 100)
            throw new IntegrationException("Некорректная сетка InTime.");
        var result = new List<ExternalEvent>();
        foreach (var day in grid.EnumerateArray())
        {
            if (!DateTime.TryParseExact(day.GetProperty("date").GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new IntegrationException("Некорректная дата InTime.");
            foreach (var lesson in day.GetProperty("lessons").EnumerateArray())
            {
                var kind = lesson.GetProperty("type").GetString();
                if (kind == "EMPTY") continue;
                if (kind != "LESSON") throw new IntegrationException("Неизвестный тип занятия InTime; расписание не подтверждено полностью.");
                var seconds = lesson.GetProperty("starts").GetInt32();
                var finish = lesson.GetProperty("ends").GetInt32();
                if (seconds is < -86400 or > 86400 || finish <= seconds || finish - seconds > 86400)
                    throw new IntegrationException("Некорректное время пары InTime.");
                // The API stores seconds relative to UTC midnight of date (6300 = 08:45 Tomsk).
                var midnight = new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc));
                var from = TimeZoneInfo.ConvertTime(midnight.AddSeconds(seconds), Zone);
                var to = TimeZoneInfo.ConvertTime(midnight.AddSeconds(finish), Zone);
                if (from >= end || to <= start) continue;
                var id = Text(lesson, "id", 100);
                var title = Text(lesson, "title", 500);
                if (id is null || title is null) throw new IntegrationException("У пары InTime нет идентификатора или названия.");
                var groups = lesson.TryGetProperty("groups", out var gs) && gs.ValueKind == JsonValueKind.Array
                    ? gs.EnumerateArray().Select(g => Text(g, "name", 100)).OfType<string>().Distinct().ToArray() : [];
                var professor = lesson.TryGetProperty("professor", out var p) ? Text(p, "fullName", 300) : null;
                string? location = null;
                if (lesson.TryGetProperty("audience", out var room))
                {
                    location = Text(room, "name", 300);
                    if (room.ValueKind == JsonValueKind.Object && room.TryGetProperty("building", out var building) && Text(building, "address", 300) is { } address)
                        location += ", " + address;
                }
                result.Add(new($"{date:yyyy-MM-dd}:{id}", title, from, to, false, location, groups, professor, Text(lesson, "lessonType", 100)));
                if (result.Count > 500) throw new IntegrationException("Слишком много пар InTime.");
            }
        }
        return result.OrderBy(e => e.Start).ThenBy(e => e.Id, StringComparer.Ordinal).ToArray();
    }

    public static IReadOnlyList<TimetableWindow> Windows(IEnumerable<ExternalEvent> events)
    {
        var result = new List<TimetableWindow>();
        foreach (var day in events.GroupBy(e => TimeZoneInfo.ConvertTime(e.Start, Zone).Date))
        {
            DateTimeOffset? end = null;
            foreach (var ev in day.OrderBy(e => e.Start))
            {
                if (end is { } previous && ev.Start > previous) result.Add(new(previous, ev.Start));
                if (end is null || ev.End > end) end = ev.End;
            }
        }
        return result;
    }

    private static string? Text(JsonElement obj, string key, int max) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
        ? new string(v.GetString()!.Where(c => !char.IsControl(c)).Take(max).ToArray()) : null;
}
