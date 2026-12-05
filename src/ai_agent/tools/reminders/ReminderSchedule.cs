using System.Globalization;

namespace AiAgent.Tools.Reminders;

public sealed class ReminderException(string message) : Exception(message);

/// <summary>Wall-clock calendar recurrence or a fixed interval anchored to the original instant.</summary>
public sealed record ReminderSchedule(DateTime LocalTime, string TimeZone, string Repeat, string AmbiguousTime = "ask", int? IntervalSeconds = null)
{
    public DateTimeOffset First()
    {
        if (LocalTime.Kind != DateTimeKind.Unspecified || LocalTime.Year is < 2000 or > 9990 ||
            Repeat is not ("none" or "daily" or "weekly" or "weekdays" or "interval") || AmbiguousTime is not ("ask" or "earlier" or "later") ||
            (Repeat == "interval" ? IntervalSeconds is null or < 60 or > 31536000 : IntervalSeconds is not null))
            throw new ReminderException("Некорректное расписание напоминания.");
        if (Repeat == "weekdays" && LocalTime.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            throw new ReminderException("Первое напоминание по будням должно приходиться на понедельник–пятницу.");
        return Resolve(LocalTime);
    }

    public DateTimeOffset? NextAfter(DateTimeOffset after)
    {
        if (Repeat == "none") return null;
        if (Repeat == "interval")
        {
            var origin = First();
            if (after < origin) return origin;
            var ticks = TimeSpan.FromSeconds(IntervalSeconds!.Value).Ticks;
            return origin.AddTicks(checked(((after - origin).Ticks / ticks + 1) * ticks));
        }
        var zone = Zone(TimeZone);
        var localNow = TimeZoneInfo.ConvertTime(after, zone).DateTime;
        var step = Repeat is "daily" or "weekdays" ? 1 : 7;
        var days = Math.Max(0, (localNow.Date - LocalTime.Date).Days);
        var candidate = LocalTime.AddDays(days / step * step);
        if (Repeat == "weekdays")
        {
            while (candidate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) candidate = candidate.AddDays(1);
        }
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
        if (Repeat == "weekdays")
            while (candidate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) candidate = candidate.AddDays(1);
        var next = Resolve(candidate);
        if (next > after) return next;
        candidate = candidate.AddDays(step);
        if (Repeat == "weekdays")
            while (candidate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) candidate = candidate.AddDays(1);
        return Resolve(candidate);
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
