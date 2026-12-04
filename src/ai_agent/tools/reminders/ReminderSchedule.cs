using System.Globalization;

namespace AiAgent.Tools.Reminders;

public sealed class ReminderException(string message) : Exception(message);

/// <summary>Calendar recurrence in the original zone, never a fixed 24-hour UTC interval.</summary>
public sealed record ReminderSchedule(DateTime LocalTime, string TimeZone, string Repeat, string AmbiguousTime = "ask")
{
    public DateTimeOffset First()
    {
        if (LocalTime.Kind != DateTimeKind.Unspecified || LocalTime.Year is < 2000 or > 9990 ||
            Repeat is not ("none" or "daily" or "weekly") || AmbiguousTime is not ("ask" or "earlier" or "later"))
            throw new ReminderException("Некорректное расписание напоминания.");
        return Resolve(LocalTime);
    }

    public DateTimeOffset? NextAfter(DateTimeOffset after)
    {
        if (Repeat == "none") return null;
        var zone = Zone(TimeZone);
        var localNow = TimeZoneInfo.ConvertTime(after, zone).DateTime;
        var step = Repeat == "daily" ? 1 : 7;
        var days = Math.Max(0, (localNow.Date - LocalTime.Date).Days);
        var candidate = LocalTime.AddDays(days / step * step);
        // During fall-back the wall clock can pass a time before its second
        // occurrence. Compare actual instants before discarding that occurrence.
        if (candidate <= localNow)
        {
            if (zone.IsAmbiguousTime(candidate) &&
                new DateTimeOffset(candidate, zone.GetAmbiguousTimeOffsets(candidate).Min()) > after)
            {
                var overlap = Resolve(candidate);
                if (overlap > after) return overlap;
            }
            // A past DST gap or a fully elapsed overlap is a missed occurrence.
            candidate = candidate.AddDays(step);
        }
        var next = Resolve(candidate);
        return next > after ? next : Resolve(candidate.AddDays(step));
    }

    private DateTimeOffset Resolve(DateTime local)
    {
        var zone = Zone(TimeZone);
        if (zone.IsInvalidTime(local))
            throw new ReminderException("Такого местного времени нет из-за перехода на летнее время. Уточни другое время у пользователя.");
        if (zone.IsAmbiguousTime(local))
        {
            if (AmbiguousTime == "ask")
                throw new ReminderException("Это местное время встречается дважды при переводе часов. Уточни первое (earlier) или второе (later) срабатывание.");
            var offsets = zone.GetAmbiguousTimeOffsets(local);
            return new DateTimeOffset(local, AmbiguousTime == "earlier" ? offsets.Max() : offsets.Min()).ToUniversalTime();
        }
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone));
    }

    public static TimeZoneInfo Zone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        { throw new ReminderException("Неизвестный часовой пояс. Используй идентификатор, например Europe/Moscow."); }
    }

    public static DateTime ParseLocal(string value)
    {
        if (!DateTime.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var local))
            throw new ReminderException("local_time должен содержать дату и местное время: yyyy-MM-ddTHH:mm:ss, без смещения UTC.");
        return DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
    }
}
