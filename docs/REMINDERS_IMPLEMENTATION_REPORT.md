# Отчёт по напоминаниям — 1 декабря 2026

Изменения оставлены локально в ветке `feature/reminders`. Commit, push и merge
не выполнялись. Корневой `README.md`, `docs/ARCHITECTURE.md` и `shared/` не
изменялись. Рабочее дерево до начала задачи было чистым.

## Результат

Реализованы четыре ITool для создания, списка, изменения и отмены; одноразовые,
ежедневные и еженедельные расписания; относительное время; UTC и исходный
часовой пояс; обработка DST с уточнением неоднозначности. Состояние и попытки
хранятся в PostgreSQL. Отдельный BackgroundService того же backend отправляет
напоминания через существующий Telegram API привязанному владельцу, включая
напоминания из CLI после возврата разговора на компьютер.

Путь: CLI/Telegram → HTTP → Redis/AgentWorker → Core/tool calling → PostgreSQL
→ фоновый ReminderWorker → Telegram API. Собственный Agent Loop остался только
в Core. Новых NuGet-пакетов нет. Архитектура, аргументы, политика восстановления
и инструкции запуска находятся в [REMINDERS.md](REMINDERS.md).

## Файлы

Добавлены:

- `src/ai_agent/tools/reminders/ReminderSchedule.cs`
- `src/ai_agent/tools/reminders/ReminderTools.cs`
- `src/ai_agent/interfaces/api/PostgresReminderStore.cs`
- `src/ai_agent/interfaces/api/ReminderWorker.cs`
- `src/ai_agent/interfaces/telegram/transport/TelegramTransport.csproj`
- `tests/ReminderTests/ReminderTests.csproj`
- `tests/ReminderTests/Program.cs`
- `tests/ReminderTests/IntegrationChecks.cs`
- `tests/ReminderTests/TestSupport.cs`
- `tests/ReminderTests/run-integration.sh`
- `tests/BackendTests/ReminderCompositionChecks.cs`
- `docs/REMINDERS.md`
- `docs/REMINDERS_IMPLEMENTATION_REPORT.md`

Изменены:

- `src/ai_agent/interfaces/api/Api.csproj`
- `src/ai_agent/interfaces/api/BackendApplication.cs`
- `src/ai_agent/interfaces/api/BackendOptions.cs`
- `src/ai_agent/interfaces/api/CoreAgentFactory.cs`
- `src/ai_agent/interfaces/api/ConsoleOperations.cs`
- `src/ai_agent/interfaces/telegram/Telegram.csproj`
- `src/ai_agent/interfaces/telegram/TelegramApi.cs`
- `tests/BackendTests/BackendTests.csproj`
- `tests/BackendTests/Program.cs`
- `tests/BackendTests/CliCompositionChecks.cs`
- `tests/BackendTests/run-integration.ps1`
- `docker-compose.yml`
- `docker/Dockerfile.tests`
- `.env.example`
- `docs/BACKEND.md`
- `docs/TELEGRAM.md`
- `docs/CONTRACTS.md`

## Выполненные проверки

На macOS arm64 локально установлен SDK 10.0.404 в игнорируемую `.dotnet`.
В игнорируемой `.uv-cache` собраны PostgreSQL 17.7, pgvector 0.8.1 и Redis
7.4.7. БД содержали только синтетические данные и слушали loopback. Тесты не
использовали настоящий Telegram, сохранённые токены или платную LLM.

Перед запуском использовалось окружение:

```sh
export PATH="$PWD/.dotnet:$PATH"
export DOTNET_CLI_HOME="$PWD/.dotnet"
export NUGET_PACKAGES="$PWD/.uv-cache/nuget"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
```

| Проверка | Команда из корня | Результат |
| --- | --- | --- |
| Shared | `dotnet build src/ai_agent/shared/Shared.csproj --no-restore --disable-build-servers -m:1 -p:UseSharedCompilation=false` | Успех, 0 ошибок/предупреждений |
| Контракты | `dotnet run --project tests/ContractTests/ContractTests.csproj --disable-build-servers -m:1 -p:UseSharedCompilation=false` | 39 проверок |
| Core и инструменты | `dotnet run --project tests/CoreTests/CoreTests.csproj --disable-build-servers -m:1 -p:UseSharedCompilation=false` | 185 проверок по группам |
| Telegram | `dotnet run --project tests/TelegramTests/TelegramTests.csproj --disable-build-servers -m:1 -p:UseSharedCompilation=false` | 57 проверок |
| Напоминания и backend | `sh tests/ReminderTests/run-integration.sh` с тестовыми PostgreSQL/Redis | 80 ReminderTests + 178 BackendTests |
| Backend Release | `dotnet publish src/ai_agent/interfaces/api/Api.csproj -c Release -o .uv-cache/reminder-publish/backend --disable-build-servers -m:1 -p:UseSharedCompilation=false` | Успех |
| CLI Release | `dotnet publish src/ai_agent/interfaces/cli/Cli.csproj -c Release -o .uv-cache/reminder-publish/cli --disable-build-servers -m:1 -p:UseSharedCompilation=false` | Успех |
| Telegram Release | `dotnet publish src/ai_agent/interfaces/telegram/Telegram.csproj -c Release -o .uv-cache/reminder-publish/telegram --disable-build-servers -m:1 -p:UseSharedCompilation=false` | Успех |
| Unix launcher | `sh tests/LaunchTests/telegram.sh` | Успех; Docker поддельный |
| macOS настройки | `sh tests/LaunchTests/telegram-settings.sh` | Успех; Keychain/Docker поддельные |
| Синтаксис runner | `sh -n tests/ReminderTests/run-integration.sh` | Успех |
| Формат diff | `git diff --check` | Успех |

Финальный интеграционный запуск использовал отдельные локальные сервисы:

```sh
DAMIR_BACKEND_TEST_DATABASE_URL='Host=127.0.0.1;Port=55439;Database=reminder_test;Username=reminder_test' \
DAMIR_BACKEND_TEST_REDIS='127.0.0.1:56389' \
sh tests/ReminderTests/run-integration.sh
```

Эта команда требует запущенных именно тестовых сервисов. Обычный runner без
этих двух переменных создаёт Docker-контейнеры сам. После проверки временные
нативные сервисы остановлены. SDK, кэш пакетов, сборки и тестовые логи остались
в игнорируемых каталогах; они не входят в изменения Git.

При первых запусках обнаружены и исправлены SQL-разделитель перед RETURNING
и очистка тестовых данных несколькими параметризованными SQL-командами.
Начальные сборки внутри ограниченной песочницы завершились ошибкой окружения;
последующие сборки и тесты выполнены успешно с разрешённым IPC/loopback.
Для дочернего процесса CLI локальный SDK добавлен в PATH. В таблице приведены
результаты окончательных запусков, а не этих неуспешных попыток.

## Подтверждённые сценарии

- CRUD через ITool/JSON Schema, сохранение результата в истории Core.
- Реальный процесс CLI на macOS с русским запросом «через две минуты»;
  настоящий backend, Redis, Core и PostgreSQL. Ответы Gateway задаёт тест.
- Фоновая доставка без входящего сообщения; восстановление после остановки
  и повторного запуска backend host с сохранённой БД и новыми соединениями.
- Восемь конкурентных обработчиков одного срабатывания без дубля;
  повторное использование одного claim и отбрасывание устаревшего token.
- Отмена до срока, после claim перед отправкой, во время уже начатой отправки;
  изменение текста/времени с инвалидированием старого claim.
- Ограниченные retry, `retry_after=600`, постоянная ошибка, исчерпание попыток,
  crash recovery и неизвестный ответ Telegram с явно возможным дублем.
- Изоляция владельцев и проектов, доставка только сохранённому получателю.
- Часовые пояса, дробные UTC-смещения, смена года/даты, DST, ежедневные и
  еженедельные повторы, объединение пропущенных повторений, пагинация.
- Прежние сценарии CLI ↔ Telegram, меню, изолированные аккаунты, память,
  контракты и наблюдаемость прошли существующие проверки.

## Непроверенное и действия команды

Docker/Docker Desktop на этом Mac отсутствует. Сборка Docker-образов,
контейнерные smoke-сценарии, Docker-ветка нового runner и PowerShell runner
не выполнялись. Проверены нативные сборки и ветка runner с готовыми БД.

Настоящие Bot API и LLM не вызывались; получение сообщения телефоном и
интерпретация фраз живой моделью не подтверждены. Старый опубликованный токен
не извлекался и не использовался. Владелец должен отозвать его, установить
Docker, настроить новый токен через `./damir telegram --configure` и выполнить
[ручной сценарий](REMINDERS.md#проверка-настоящего-telegram).

Доставка при остановленном backend/выключенном компьютере не реализована.
У старого `telegram-isolated` нет companion-привязки, поэтому напоминания
в этом режиме отклоняются. Неопределённый результат Telegram допускает повтор;
exactly-once не заявляется. Будущий неоднозначный/несуществующий DST-момент
переводит повторение в `needs_attention` до уточнения пользователя.

После ревью можно использовать название коммита
`feat: add persistent Telegram reminders with transactional delivery`.
Коммит не создан.
