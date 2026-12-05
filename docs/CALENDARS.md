# Календари

Общий backend регистрирует `calendar.list_events`, `calendar.create_event`,
`calendar.update_event`, `calendar.delete_event` и `external_calendar.list_events`
через существующий ITool/ToolRegistry. Собственного Agent Loop здесь нет.
CLI и Telegram используют один настроенный календарь владельца/проекта backend.

## Google: первое подключение на macOS

1. Создай **отдельный тестовый календарь** в Google Calendar, скопируй его Calendar ID
   из настроек интеграции. Не используй реальные личные события для демонстрации.
2. В Google Cloud включи Calendar API, настрой OAuth consent screen и test user,
   создай OAuth client типа **Desktop app**. Скачай client JSON **вне репозитория**.
3. Из той же рабочей папки, которую запускаешь через `damir`, выполни помощник:

   ```sh
   dotnet run --project /absolute/path/Personal-AI-Agent/examples/GoogleCalendarConnect \
     -p:RunWorkingDirectory="$(pwd -P)" -- \
     "$HOME/.config/damir/google-client.json" \
     "$HOME/.config/damir/google-calendar.json" \
     'TEST_CALENDAR_ID'
   ```

   Используй .NET 10; если SDK установлен локально, замени `dotnet` абсолютным
   путём `/absolute/path/Personal-AI-Agent/.dotnet/dotnet`.
   `RunWorkingDirectory` сохраняет рабочую папку вызова: без него `dotnet run`
   запускает помощник из каталога его проекта, и привязка OAuth не совпадёт
   с workspace launcher.
   `DAMIR_MEMORY_OWNER` по умолчанию `local`; project по умолчанию вычисляется
   из текущей рабочей папки так же, как launcher. Если явно задаёшь project в
   launcher, задай тот же `DAMIR_MEMORY_PROJECT` при подключении OAuth.
4. Открой показанный URL, войди **самостоятельно** и разреши scope
   `calendar.events.owned`. Помощник слушает только `127.0.0.1` на случайном порту,
   проверяет state, использует PKCE S256 и ждёт до пяти минут. Код/токены не печатает.
5. Результат — файл с refresh token, client ID/secret, calendar ID и привязкой scope.
   На Unix он создаётся с правами `0600`; новый родительский каталог — `0700`.
   Уже существующий файл не заменяется без `--replace`. Не клади файл под workspace,
   не передавай его модели и не добавляй в Git. Access token хранится только в памяти.

Используется [официальный desktop OAuth](https://developers.google.com/identity/protocols/oauth2/native-app).
Внешнее приложение в режиме Testing может получать ограниченный срок refresh token;
после отзыва/истечения повтори подключение. Ошибки Google не выводят тело ответа.

## Запуск с Docker

Базовый запуск без Google продолжает работать. Для Google нужен дополнительный
read-only mount только в backend; файл не монтируется в shell-sandbox.
Обычный launcher поддерживает переменную Docker Compose `COMPOSE_FILE`:

```sh
export DAMIR_GOOGLE_AUTH_FILE="$HOME/.config/damir/google-calendar.json"
export DAMIR_CALENDAR_UID="$(id -u)" DAMIR_CALENDAR_GID="$(id -g)"
export COMPOSE_FILE=/absolute/path/Personal-AI-Agent/docker-compose.yml:/absolute/path/Personal-AI-Agent/docker-compose.calendar.yml
cd /absolute/path/to/test-workspace
/absolute/path/Personal-AI-Agent/damir run
```

Для ручного запуска Compose из репозитория явно задай тот же workspace и scope:

```sh
export DAMIR_WORKSPACE=/absolute/path/to/test-workspace
export DAMIR_MEMORY_OWNER=local
export DAMIR_MEMORY_PROJECT=calendar-lab-test
export DAMIR_GOOGLE_AUTH_FILE="$HOME/.config/damir/google-calendar.json"
export DAMIR_CALENDAR_UID="$(id -u)" DAMIR_CALENDAR_GID="$(id -g)"
# OAuth-помощник должен быть запущен с теми же owner/project.
docker compose --profile backend -f docker-compose.yml -f docker-compose.calendar.yml \
  up -d --build backend
```

Остальная инфраструктура (PostgreSQL, Redis, gateway, shell, web search) должна
быть запущена для **того же Compose project** и использовать те же IPC volumes.
Не смешивай ручные экземпляры с работающим launcher, который выделяет свои IPC.
Полный самостоятельный вариант:
`docker compose --profile backend -f docker-compose.yml -f docker-compose.calendar.yml up -d --build postgres redis gateway shell-sandbox web-search backend`.
Ключи backend/gateway и пароль БД берутся из локального `.env` или окружения.
Для теста без embeddings задай `DAMIR_MEMORY_ENABLED=0`; обычная память диалога
в PostgreSQL сохраняется. Затем теми же `-f` запусти `run --rm cli`.

Override запускает backend с **не root UID владельца файла**, чтобы не ослаблять
права `0600`, и добавляет ему группу `65532` для доступа к IPC shell/GitHub MCP.
Сокеты имеют права `0660`; пользователи вне этой группы не могут подключаться.
Файл Google по-прежнему читается только владельцем и монтируется только в backend.
Не задавай UID 0. На другой платформе проверь доступность mount
выбранному непривилегированному пользователю. Для запуска backend без Docker
достаточно `DAMIR_GOOGLE_AUTH_FILE` с абсолютным путём вне `AGENT_WORKSPACE`.

## Поведение и ограничения

- `list_events`: RFC3339 start/end с явным смещением, интервал до 93 дней,
  страницы по 50 событий; модель должна продолжать по next_page_token.
  Google раскрывает повторения через singleEvents; all-day даты сохраняются.
- Создание требует название, начало, конец и стабильный request_id (32 hex).
  Повтор после потери ответа использует тот же id, чтобы не создать дубликат.
  При конфликте сначала проверь список.
- Изменение требует id и etag из списка. `If-Match` предотвращает потерю
  конкурентного изменения. Встречи с участниками и повторяющиеся серии не
  меняются инструментом: они могут отправить уведомления другим людям.
- `delete_event` **не удаляет**, а возвращает предварительный просмотр.
  В CLI введи `/calendar-delete ID`, проверь событие и отдельно введи `УДАЛИТЬ`.
  Вставка текста не считается подтверждением. HTTP-вызов удаления требует
  Bearer-ключ backend, `confirmed: true` и текущий etag. Из sandbox ключ недоступен.
- Неясное время/длительность/выбор события агент должен уточнять. Сам API требует
  смещение UTC и не угадывает время по часам сервера.
- При сетевом сбое записи не повторяются автоматически: результат мог сохраниться.
  Список событий, названия и описания считаются недоверенными данными.

Условные изменения соответствуют [Google resource versioning](https://developers.google.com/workspace/calendar/api/guides/version-resources).

## ТГУ InTime: группа 972301

Для текущей демонстрации используется расписание группы 972301:

```sh
export DAMIR_EXTERNAL_CALENDAR_URL='https://intime.tsu.ru/schedule/group/aa30cf34-6279-11e9-8107-005056bc52bb/a439f41a-2c83-11ee-8151-005056bc52bb'
export DAMIR_TIMEZONE=Europe/Moscow
```

Перезапусти единственный backend из того же workspace. Инструмент остаётся
`external_calendar.list_events`; ссылка группы выбирает публичный API InTime
`/api/web/v2/schedule/week`. Даты API — `YYYY-MM-DD`, длинный интервал разбивается
на недели. Доступ не требует OAuth. Обычные HTTPS ICS по-прежнему поддержаны.

Примеры: «Пары сегодня», «Расписание завтра», «На неделю», «Ближайшая пара»,
«Кто ведёт и где проходит?», «Какие окна между парами?». Вся группа показывается
с подгруппами, одновременные занятия не объединяются. Окна — промежутки между
объединением занятий всей группы; индивидуальные окна зависят от подгруппы.
Границы дня и время занятий — **Asia/Tomsk (UTC+7)**. Личные напоминания остаются
в настроенном **Europe/Moscow (UTC+3)**; в ответе нужно подписывать обе зоны.
Отсутствующая аудитория/преподаватель не угадываются, ошибка API не означает
пустое расписание. Источник читается заново при каждом запросе, без фонового polling.

«Напомни за 15 минут до [конкретной пары]»: агент перечитывает расписание,
при нескольких совпадениях уточняет выбор, затем создаёт одноразовое напоминание
с предметом, подгруппой, временем и местом. Автоматической подписки на переносы
или отмены нет: при изменении расписания напоминание нужно обновить отдельно.

## Внешний ICS

Задай `DAMIR_EXTERNAL_CALENDAR_URL=https://.../schedule.ics` и `DAMIR_TIMEZONE`,
например `Europe/Moscow`, затем пересоздай backend. Источник настраивается
владельцем, а не моделью. URL подписки может быть секретом: не публикуй его.
Поддерживаются HTTPS/443, только публичные IP, без redirect и userinfo;
DNS проверяется и соединение привязывается к проверенному адресу.

Поддержка iCal.NET 5.2.4: DATE/DATE-TIME, UTC и системные IANA-зоны, floating
время в DAMIR_TIMEZONE, ежедневные/еженедельные/месячные/годовые RRULE,
EXDATE, RECURRENCE-ID, отменённые события. All-day end исключающий. При DST
повтор сохраняет местный час; несуществующее время даёт ошибку, неоднозначное
время трактуется как первое вхождение по RFC5545. Произвольные нестандартные
VTIMEZONE не заявлены: неизвестный TZID отклоняется.

Ограничения: 2 MB, до 500 описаний/результатов, интервал до 93 дней (1900–2100),
ограниченная оценка повторений. Слишком частые/сложные правила отклоняются.
Никакие события внешнего календаря не изменяются.

## Проверки и демонстрация

Совместимость IPC с UID владельца Google проверяется после сборки
`personal-ai-agent-shell-sandbox`: `sh tests/ipc-permissions-smoke.sh`.
В изолированных контейнерах без сети проверяются оба сокета: обычный UID
и другой UID с группой `65532` получают ответ, посторонний UID — отказ.

`dotnet run --project tests/IntegrationTests` проверяет Google через fake HTTP,
а ICS — через локальные фикстуры и настоящий loopback HTTP. Это **не проверка
реального аккаунта Google**. После ручной авторизации на тестовом календаре:

1. «Что у меня завтра в календаре?»
2. «Создай событие Лабораторная проверка [полная дата] с 17:00 до 17:30, Москва».
3. «Перенеси Лабораторную проверку на 18:00, сохрани длительность».
4. Проверь в отдельном Google Calendar; затем используй `/calendar-delete ID`.
5. Подключи InTime по инструкции выше и спроси «Когда следующее занятие группы 972301?».

Результаты настоящих Google-проверок записаны отдельно в отчётах запуска;
unit-тесты сами по себе не подтверждают подключение аккаунта.
`dotnet run --project tests/IntegrationTests -- --live-tsu` проверяет публичный API
InTime; `--live-ics` оставлен для исторической регрессии публичного ICS.
