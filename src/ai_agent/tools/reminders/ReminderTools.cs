using System.Text.Json;
using AiAgent.Shared;

namespace AiAgent.Tools.Reminders;

public sealed record Reminder(string Id, string Text, string Status, DateTimeOffset? NextAt, ReminderSchedule Schedule,
    string? LastResult, DateTimeOffset? LastDeliveredAt);
public sealed record ReminderPage(IReadOnlyList<Reminder> Items, string? NextAfterId);

// Integration-local port; transport, ownership and database details never enter tool arguments.
public interface IReminderService
{
    Task<Reminder> CreateAsync(string text, ReminderSchedule schedule, DateTimeOffset due, CancellationToken ct);
    Task<ReminderPage> ListAsync(bool includeInactive, string? afterId, CancellationToken ct);
    Task<Reminder> UpdateAsync(string id, string? text, ReminderSchedule? schedule, DateTimeOffset? due, CancellationToken ct);
    Task<Reminder> CancelAsync(string id, CancellationToken ct);
    Task<Reminder> SnoozeAsync(string id, int seconds, CancellationToken ct);
}

public static class ReminderTools
{
    public const string Instructions = """
        Напоминания: используй reminders.create/list/update/cancel/snooze только по просьбе пользователя.
        Не обещай создание или доставку до успешного результата инструмента. Уведомления идут в личный привязанный Telegram,
        даже когда разговор в консоли; компьютер и backend должны работать. Относительное «через N минут» передавай как after_seconds=N*60.
        Для «завтра» и дней недели используй текущую дату/часовой пояс из системного контекста, передавай полную local_time и repeat.
        Если время, дата, часовой пояс или выбор напоминания неоднозначны, уточни у пользователя. Никогда не выбирай earlier/later сам.
        Перед изменением/отменой найди точный id через reminders.list (при необходимости прочитай все страницы).
        При нескольких совпадениях уточни выбор. update с расписанием полностью заменяет его: сохрани прежний repeat, если пользователь не отменял повторение.
        При простое повторения объединяются в одно уведомление, затем продолжаются с ближайшего будущего времени.
        Для «каждые пять минут» используй repeat=interval, interval_seconds=300, after_seconds=300; минимальный интервал 60 секунд.
        Для «по будням» используй repeat=weekdays и local_time ближайшего будущего буднего дня (понедельник–пятница).
        reminders.snooze(id,after_seconds) откладывает только ближайшее активное уведомление на указанное число секунд
        от более позднего из текущего времени и next_at; исходный ритм повторения сохраняется. Для изменения всего расписания используй update.
        При ошибке инструмента объясни её, не утверждай, что действие выполнено. При неизвестном результате записи сначала проверь список.
        """;

    public static IEnumerable<ITool> Create(IReminderService service, TimeProvider clock, TimeZoneInfo zone) =>
        new[] { "create", "list", "update", "cancel", "snooze" }.Select(operation => new ReminderTool(operation, service, clock, zone));

    private sealed class ReminderTool(string operation, IReminderService service, TimeProvider clock, TimeZoneInfo zone) : ITool
    {
        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        public string Name => "reminders." + operation;
        public string Description => operation switch
        {
            "create" => "Create a persistent Telegram reminder. Exactly one of after_seconds or local_time. Daily/weekly/weekdays preserve local wall time. Interval requires interval_seconds >= 60 and repeats from the original start instant. Requires linked Telegram. Ask about ambiguous dates/times. Success confirms storage, not delivery.",
            "list" => "List this owner's reminders in this project, including failed/needs_attention. Use next_after_id for further pages; include_inactive also shows completed/cancelled.",
            "update" => "Change text and/or replace the complete schedule of a reminder by id. Obtain id from reminders.list. A supplied schedule defaults to non-repeating. Can resume a failed reminder with a new future schedule.",
            "snooze" => "Postpone only the nearest active notification by after_seconds from max(now,next_at), preserving the original recurrence anchor. Obtain id from reminders.list. Completed/cancelled reminders cannot be snoozed.",
            _ => "Cancel a reminder by id from reminders.list. Prevents future delivery after cancellation commits; cannot recall an already started Telegram request."
        };

        public IReadOnlyDictionary<string, JsonElement> Parameters
        {
            get
            {
                var properties = new Dictionary<string, object>();
                if (operation is "update" or "cancel" or "snooze") properties["id"] = new { type = "string", pattern = "^[a-f0-9]{32}$" };
                if (operation == "snooze") properties["after_seconds"] = new { type = "integer", minimum = 1, maximum = 31536000 };
                if (operation is "create" or "update")
                {
                    properties["text"] = new { type = "string", minLength = 1, maxLength = 2000 };
                    properties["after_seconds"] = new { type = "integer", minimum = 1, maximum = 31536000 };
                    properties["local_time"] = new { type = "string", description = "Full local date/time yyyy-MM-ddTHH:mm:ss, without offset." };
                    properties["time_zone"] = new { type = "string", description = "Defaults to DAMIR_TIMEZONE; e.g. Europe/Moscow." };
                    properties["repeat"] = new { type = "string", @enum = new[] { "none", "daily", "weekly", "weekdays", "interval" } };
                    properties["interval_seconds"] = new { type = "integer", minimum = 60, maximum = 31536000, description = "Required only for repeat=interval. Fixed seconds, not wall-clock recurrence." };
                    properties["ambiguous_time"] = new { type = "string", @enum = new[] { "ask", "earlier", "later" }, description = "Default ask. Use earlier/later only after user chose which occurrence during DST overlap." };
                }
                if (operation == "list")
                {
                    properties["include_inactive"] = new { type = "boolean" };
                    properties["after_id"] = new { type = "string", pattern = "^[a-f0-9]{32}$" };
                }
                return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(new
                {
                    type = "object", properties, required = operation == "create" ? new[] { "text" } : operation == "list" ? [] : operation == "snooze" ? new[] { "id", "after_seconds" } : new[] { "id" }, additionalProperties = false
                }))!;
            }
        }

        public async Task<ToolResult> ExecuteAsync(IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken cancellationToken = default)
        {
            try
            {
                // Validate also for direct callers outside ToolRegistry.
                var allowed = Parameters["properties"];
                if (arguments.Keys.Any(k => !allowed.TryGetProperty(k, out _))) throw new ReminderException("Неизвестные аргументы напоминания.");
                string? String(string key) => arguments.TryGetValue(key, out var value) ? value.GetString() ?? throw new ReminderException("Пустой аргумент " + key) : null;
                string Id(string key) => ValidId(String(key));
                object result;
                if (operation == "list")
                    result = await service.ListAsync(arguments.TryGetValue("include_inactive", out var inactive) && inactive.GetBoolean(),
                        arguments.ContainsKey("after_id") ? Id("after_id") : null, cancellationToken);
                else if (operation == "cancel") result = await service.CancelAsync(Id("id"), cancellationToken);
                else if (operation == "snooze")
                {
                    if (!arguments.TryGetValue("after_seconds", out var delayValue) || !delayValue.TryGetInt32(out var delay) || delay is < 1 or > 31536000)
                        throw new ReminderException("after_seconds: целое число 1–31536000.");
                    result = await service.SnoozeAsync(Id("id"), delay, cancellationToken);
                }
                else
                {
                    var text = String("text");
                    if (text is not null) ValidateText(text);
                    if (operation == "create" && text is null) throw new ReminderException("Нужен текст напоминания.");
                    var hasSchedule = arguments.Keys.Any(k => k is "after_seconds" or "local_time" or "time_zone" or "repeat" or "ambiguous_time" or "interval_seconds");
                    if (operation == "update" && text is null && !hasSchedule) throw new ReminderException("Укажи новый текст или расписание.");
                    ReminderSchedule? schedule = null;
                    DateTimeOffset? due = null;
                    if (hasSchedule || operation == "create")
                    {
                        var now = clock.GetUtcNow();
                        var tz = ReminderSchedule.Zone(String("time_zone") ?? zone.Id);
                        var repeat = String("repeat") ?? "none";
                        int? interval = arguments.TryGetValue("interval_seconds", out var intervalValue) && intervalValue.TryGetInt32(out var intervalNumber)
                            ? intervalNumber : arguments.ContainsKey("interval_seconds") ? throw new ReminderException("interval_seconds должен быть целым числом.") : null;
                        var ambiguity = String("ambiguous_time") ?? "ask";
                        var local = String("local_time");
                        if (arguments.TryGetValue("after_seconds", out var seconds))
                        {
                            if (local is not null || repeat is not ("none" or "interval") || !seconds.TryGetInt32(out var delay) || delay is < 1 or > 31536000)
                                throw new ReminderException("after_seconds: целое число 1–31536000, только для none/interval и без local_time.");
                            due = now.AddSeconds(delay);
                            var wall = TimeZoneInfo.ConvertTime(due.Value, tz).DateTime;
                            // Relative time already names an unambiguous instant, including a DST overlap.
                            if (tz.IsAmbiguousTime(wall)) ambiguity = TimeZoneInfo.ConvertTime(due.Value, tz).Offset == tz.GetAmbiguousTimeOffsets(wall).Max() ? "earlier" : "later";
                            schedule = new(wall, tz.Id, repeat, ambiguity, interval);
                        }
                        else
                        {
                            if (local is null) throw new ReminderException("Укажи after_seconds или полную local_time.");
                            schedule = new(ReminderSchedule.ParseLocal(local), tz.Id, repeat, ambiguity, interval);
                            due = schedule.First();
                        }
                        _ = schedule.First();
                        if (due <= now) throw new ReminderException("Время уже прошло. Уточни у пользователя будущую дату и время.");
                    }
                    result = operation == "create"
                        ? await service.CreateAsync(text!, schedule!, due!.Value, cancellationToken)
                        : await service.UpdateAsync(Id("id"), text, schedule, due, cancellationToken);
                }
                return new ToolResult { Success = true, Content = JsonSerializer.Serialize(result, Json) };
            }
            catch (ReminderException e) { return new ToolResult { Success = false, Content = "", Error = e.Message }; }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException or OverflowException)
            { return new ToolResult { Success = false, Content = "", Error = "Некорректные аргументы напоминания. Проверь типы, дату и часовой пояс." }; }
        }
    }

    public static void ValidateText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 2000 || text.Any(c => char.IsControl(c) && c is not ('\n' or '\t')))
            throw new ReminderException("Текст напоминания должен содержать 1–2000 символов без управляющих кодов.");
    }
    public static string ValidId(string? id) => id is { Length: 32 } && id.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9')
        ? id : throw new ReminderException("Нужен id из reminders.list.");
}
