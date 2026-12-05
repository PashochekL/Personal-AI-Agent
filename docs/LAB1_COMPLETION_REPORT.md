# Лабораторная 1: реализация и проверка

> Исторический отчёт прежнего запуска. Текущие InTime, российские площадки и
> ночные проверки: [LAB1_OVERNIGHT_REPORT.md](LAB1_OVERNIGHT_REPORT.md).
> Прежние результаты GOV.UK/Shopify не подтверждают текущие источники.

Дата: **1 декабря 2026, Europe/Moscow**. Проект: Дамир / «бурмалда».
Рабочая ветка: **feature/reminders**.

Реализованы доступные без личных внешних доступов части задания. Настоящие
Google Calendar, доставка Telegram, chat-модель и GitHub MCP требуют подключения
владельцем; их успешный E2E **не заявляется**. Langfuse проверен локальным OTLP
приёмником, не внешним аккаунтом. Результат нельзя считать подтверждением
автоматического получения 60 баллов.

## 1. Матрица требований и доказательств

Уровни: **U** — автоматические unit/fake-тесты; **I** — настоящие локальные
HTTP/PostgreSQL/Redis/Docker; **E** — настоящий внешний публичный API или реальная
локальная модель; **H** — требуется действие/доступ человека.

Распределение внутри групп 30/20/10 ниже принято **для внутреннего аудита**, а не
выдано за официальную побалльную разбивку преподавателя. «Оценка» — консервативное
покрытие доказательствами, не оценка за код и не обещание баллов.

| Критерий | Макс. | Внутр. оценка | Реализация | Фактическое состояние / проверка |
| --- | ---: | ---: | --- | --- |
| Собственный Agent Loop, последовательные native tool calls | 6 | 6 | `core/Agent.cs`, `ToolRegistry.cs`, `gateway/LiteLlmClient.cs` | U/I: настоящий Core, несколько вызовов, ошибки, завершение, cancellation; модель в композиционных тестах scripted |
| Чтение/редактирование файлов, каталоги | 4 | 4 | `tools/filesystem/FileSystemTools.cs` | U/I: чтение, запись, edit, directory, границы workspace, symlink; настоящая Docker-папка |
| AGENTS.md / SKILL.md и иерархия | 4 | 4 | `core/Instructions.cs`, `examples/skills/` | U: 33 проверки инструкций, приоритетов и безопасного чтения; навык поиска товаров добавлен |
| LLM через единый шлюз | 4 | 3 | `gateway/`, `CoreAgentFactory.cs`, `config/litellm.yaml` | U/I/E: native Responses contract; настоящий LiteLLM с Ollama embeddings. H: нет входа в chat-провайдер |
| MCP-серверы | 3 | 2 | `core/McpTools.cs`, `examples/ShellSandbox/McpStdioBroker.cs` | U/I: MCP transport/discovery/tools, 5 проверок; H: GitHub credential отсутствует |
| Shell и инструменты ОС | 3 | 3 | `tools/shell/`, `sandbox/`, `examples/ShellSandbox/` | U/I: настоящий PowerShell в Docker, последовательные команды и timeout |
| Пользовательский интерфейс | 3 | 2 | `interfaces/cli/`, `interfaces/telegram/` | U/I: оба production-контейнера, CLI/Telegram protocol tests, «бурмалда» видна в CLI и подключении Telegram; H: живой бот |
| Context window / compaction | 3 | 3 | `core/ContextWindow.cs`, `Agent.cs` | U/I: 26 context checks, сохранение summary, лимиты и continuation; compaction использует тот же бюджет |
| **Ядро** | **30** | **27** | | |
| Gateway: токены, денежные бюджеты, маршрутизация, журнал | 5 | 4 | `interfaces/api/GatewayBudget.cs`, `gateway/`, `config/litellm.yaml` | U/I: 29 проверок, конкурентные лимиты, перезапуск, неизвестный usage/ошибки; H: тарифы владельца и живой chat |
| Краткосрочная/долговременная память, vector search | 5 | 5 | `memory/PostgresContextStore.cs`, `PostgresLongTermMemory.cs` | U/I/E: PostgreSQL/pgvector, перезапуск/изоляция; реальная embeddinggemma:300m через Ollama → LiteLLM |
| Два интерфейса с общей памятью и очередью | 4 | 4 | `interfaces/api/{AgentWorker,PostgresTaskStore,RedisTaskQueue}.cs`, HTTP client | U/I: CLI ↔ Telegram, A → B → A, блокировки/идемпотентность, общая история; Telegram API заменён контролируемым транспортом |
| Изолированная песочница | 3 | 3 | `docker-compose.yml`, `docker/Dockerfile.shell-sandbox`, `sandbox/` | I: network none, read-only root, непривилегированный пользователь, отдельные workspace/IPC двух профилей |
| JSON-логи, трассы, токены и дашборд расходов | 3 | 3 | `observability/`, `BackendApplication.cs`, `spending.html` | U/I: 33 OTEL checks, локальный protobuf receiver; HTTP → очередь → Worker → Core → LLM/tools; авторизованный HTTP dashboard; H: внешний Langfuse UI |
| **Harness** | **20** | **19** | | |
| Интернет-поиск | 2 | 2 | `tools/web/`, `examples/WebSearchService/` | U/I/E: Bing RSS реально вернул результаты; ограничение размера, XML/URL validation |
| Напоминания по расписанию | 2 | 1.5 | `tools/reminders/`, `PostgresReminderStore.cs`, `ReminderWorker.cs` | U/I: 80 проверок; Core → PostgreSQL → worker → привязанный получатель после перезапуска, без нового сообщения. H: новый токен и реальная доставка Telegram |
| Личный календарь Google | 2 | 1 | `tools/integrations/GoogleCalendar.cs`, `GoogleOAuth.cs`, `examples/GoogleCalendarConnect/` | U/I: list/create/update/preview+confirmed delete, PKCE/state, refresh, scope, etag, ошибки. H: человек проходит OAuth на тестовом календаре |
| Внешний календарь | 2 | 2 | `tools/integrations/ExternalCalendar.cs` | U/I/E: ICS фикстуры, локальный HTTP и настоящий ICS GOV.UK; RRULE/EXDATE/RECURRENCE-ID, DST, all-day |
| GitHub | 2 | 1 | GitHub MCP broker, `CoreAgentFactory.ConnectGithubAsync` | U/I: существующая композиция и MCP-тесты. H: реальный GitHub read-only доступ не настроен |
| **Функциональность** | **10** | **7.5** | | |
| **Всего подтверждённого покрытия** | **60** | **53.5** | | Часть разницы обусловлена отсутствующими внешними доступами, а не заглушками |

Дополнительно: `shopping.search` действительно запрашивает два независимых
магазина (Pimoroni, The Pi Hut), возвращает цены/валюту/наличие/ссылки и сравнивает
только одну валюту. Это **не подтверждённая интеграция российских маркетплейсов**;
бонус зависит от трактовки задания преподавателем. Умный дом не заявлен: устройства,
аккаунт и разрешённый API не предоставлены. Физических команд и покупок не было.

## 2. Что было готово до этого продолжения

Существовали Core, native Responses/tool calling, файловые инструменты, чтение
инструкций/навыков, MCP, shell sandbox, Bing RSS, LiteLLM, PostgreSQL/pgvector,
Redis/Worker, CLI и Telegram, compaction, JSON/OTEL/Langfuse exporter.
Их не переписывали; проверка опиралась на код, тесты и настоящий запуск.

В рабочем каталоге уже находилась незакоммиченная реализация напоминаний:
расписание и timezone, PostgreSQL reminders/outbox, lease/fencing, попытки
доставки, привязанный получатель Telegram, create/list/update/cancel, transport
project и тесты. Эти изменения сохранены. Повторный запуск в этой задаче впервые
проверил их здесь именно с Docker PostgreSQL/Redis. Старый
`REMINDERS_IMPLEMENTATION_REPORT.md` описывает прошлый этап; его тогдашние
ограничения среды не отменяют новые результаты этого отчёта.

Исходный статус и diff сохранены локально в игнорируемом `.uv-cache/lab1-start-*`.
Все пути, существовавшие в начальном незакоммиченном состоянии, остались на месте.

## 3. Что реализовано в этом продолжении

- Google Calendar через официальный REST API и OAuth Desktop helper: loopback,
  PKCE S256/state, refresh token вне workspace/Git, приватные права, запрет symlink,
  привязка owner/project. Стабильный event id, conditional patch/delete с etag.
  Удаление моделью запрещено: отдельный явный ввод в CLI. Приглашения и изменения
  серий не выполняются, чтобы не уведомлять посторонних.
- Универсальный read-only ICS через iCal.NET 5.2.4. Повторы и исключения, DST,
  all-day/floating даты; предельные размеры/интервалы/сложность; запрет private IP
  и redirect. Источник задаёт владелец, не модель.
- PostgreSQL-журнал и месячные денежные бюджеты: учёт Responses, compaction,
  embeddings; атомарные резервы, безопасный отказ, отсутствие автоматических
  повторов платного запроса. Неизвестные стоимости не считаются бесплатными.
- Работающий локальный `/dashboard`, авторизованный `/spending`, `/costs` в CLI
  и Telegram. Прозрачная оценка USD по тарифам владельца. Трассы billing/embedding
  связаны с текущей задачей; известные новые инструменты различимы в telemetry.
- Расширяемый `IProductSource`, два настоящих публичных адаптера Shopify,
  нормализация/сортировка, rate limit/cache, ошибки отдельных магазинов, навык
  `examples/skills/product-search/SKILL.md`. Чужие валюты не пересчитываются наугад.
- Строгая валидация параметров, RFC3339, приватных OAuth-файлов; тесты новых
  интеграций и бюджета; единый Unix runner лабораторной и документация подключения.

Общие модели/контракты в `shared/` не менялись. Agent Loop остаётся только в Core.
Корневые `README.md`, `AGENTS.md` и `docs/ARCHITECTURE.md` не изменены.

## 4. Выполненные проверки

Команды выполнялись на macOS arm64, .NET SDK 10.0.404, Docker Desktop. Для
существующих PowerShell smoke-скриптов использован официальный переносимый
PowerShell 7.7.0 в `.uv-cache/pwsh`; системные установки не менялись.

| Команда / набор | Реальный результат | Уровень |
| --- | --- | --- |
| `sh tests/Lab1/run-integration.sh` | Прошёл: Contract 39, Core 185 по группам, CLI 20, Telegram 57, Observability 33, Budget 29, Reminder 80, Backend 184, Memory 64 + 11 history. Integration в этом общем прогоне — 60; последующие новые проверки отдельно доведены до 71 | U/I: выделенные Docker PostgreSQL/pgvector/Redis |
| `dotnet run --project tests/IntegrationTests` после последних правок | **71** проверка прошла | U/I: OAuth, Google fake HTTP, локальный HTTP ICS, security/normalization/shopping |
| `dotnet run --project tests/IntegrationTests -- --live-shopping` | Обе реальные витрины вернули по 5 предложений `mouse`, GBP; 62 проверки на тот момент | E: настоящие публичные GET, без покупок |
| `dotnet run --project tests/IntegrationTests -- --live-web --live-ics` | Bing RSS и ICS GOV.UK ответили; 63 проверки на тот момент | E: настоящие внешние источники |
| `pwsh -File tests/MemoryTests/run-integration.ps1 -WithEmbeddings` | **66** memory + **11** shared-history; `Ollama → LiteLLM → pgvector → Core checks passed (scripted response model)` | I/E: настоящие embeddinggemma:300m и LiteLLM, scripted chat |
| `pwsh -File tests/BackendTests/run-container-smoke.ps1` | Прошёл: production API, Redis, отсутствие Gateway, сохранение ошибки; затем CLI с локальным gateway double, usage/context | I: настоящие контейнеры, fake chat API |
| `pwsh -File tests/TelegramTests/run-container-smoke.ps1` | Прошёл: Compose, build, непривилегированная запись state; без credentials отказ до сети | I, Telegram network отключён |
| `pwsh -File tests/TelegramTests/run-isolation-smoke.ps1` | Прошёл: два backend, приватные workspace/IPC, networkless shell, Core вызывает настоящий shell, чужие файлы недоступны | I |
| `docker build -f docker/Dockerfile.shell-sandbox -t damir-persistent-shell-check .` + `sh tests/shell-sandbox-smoke.sh` | Прошёл: последовательные команды, сохранение состояния и timeout | I |
| `tests/project-workspace-smoke.ps1` внутри sandbox с отдельным macOS bind mount | Прошёл: прочитан marker, файл result создан в настоящей папке хоста; собственная fixture удалена | I: macOS filesystem ↔ Docker |
| `docker build -f docker/Dockerfile.tests -t personal-ai-agent-tests .` | Прошёл полный автономный образ, включая новые Integration/Budget и Unix launcher. DB-части Memory/Budget/Reminder в этом образе явно skip; они отдельно пройдены выше | U/I |
| Финальный IntegrationTests в готовом test-образе с последними OAuth-файлами, `--network none` | 71 проверка; финальный Git-boundary случай также проверен в Linux | U/I |
| `dotnet build src/ai_agent/shared/Shared.csproj` | Успех, 0 warnings / errors | Сборка |
| `dotnet publish` Api, Cli, Telegram `-c Release` | Все три успешно опубликованы; HTML dashboard включён в publish | Сборка |
| `dotnet build examples/GoogleCalendarConnect/GoogleCalendarConnect.csproj` | Успех, 0 warnings / errors | Сборка |
| `dotnet list src/ai_agent/interfaces/api/Api.csproj package --vulnerable --include-transitive` | NuGet на момент проверки не сообщил уязвимых пакетов | Advisory check, не гарантия отсутствия уязвимостей |
| Compose round-trip пустых/непустых тарифов; `node --check` JS dashboard; `sh -n` runners; `git diff --check` | Прошли | Конфигурация/синтаксис |

Логи фактических запусков сохранены локально в `.uv-cache/lab1-*.log` (игнорируются
Git). Не складывай туда настоящие секреты. Тесты не ослаблялись и не удалялись.
В ходе работы исправлены ошибки компиляции новых файлов, копирование dashboard
в publish и идентификация публичного API-клиента честным User-Agent. Отказы
антибота не обходились, браузерный User-Agent не имитировался.

Особенно проверены: несколько tool calls, compaction, сохранение после
перезапуска, vector search, связь трассы через PostgreSQL/Redis, CLI ↔ Telegram,
scope владельца/проекта, отмена/доставка напоминания после перезапуска без ввода.

## 5. Что не проверялось через настоящий аккаунт

- **Telegram:** прежний опубликованный токен скомпрометирован, не использовался.
  Нужен новый BotFather token и привязка своего private chat. Транспорт тестируется
  локально, автоматическая доставка в настоящий Telegram пока не подтверждена.
- **Google:** Desktop OAuth client/refresh token отсутствуют. Все доступные
  автоматические проверки пройдены; настоящее создание/перенос/удаление только
  после авторизации владельца на отдельном тестовом календаре.
- **Chat LLM:** файлов действующей авторизации ChatGPT gateway не обнаружено.
  Настоящий LiteLLM проверен с embeddings; native chat Responses — fake gateway.
- **GitHub:** credential приложения Дамир в штатном macOS-хранилище отсутствует
  (проверено наличие без вывода секретов). Реальный GitHub MCP/API E2E не выполнен.
- **Langfuse:** внешний проект/ключи не предоставлены. Отправка OTLP, headers,
  redaction, errors/redirect проверены настоящим локальным HTTP receiver.
- **Умный дом:** нет предоставленных устройств/API. Симулятор не выдаётся за
  выполненную реальную интеграцию.

## 6. Запуск и демонстрация на macOS

Подробная установка: [INSTALL.md](INSTALL.md). Запусти Docker Desktop. SDK .NET 10
нужен для локальных проверок; обычный launcher собирает контейнеры самостоятельно.
Запускай из отдельной тестовой папки, не из домашнего каталога.

```sh
cd /absolute/path/Personal-AI-Agent
./damir login                    # ручной вход владельца в chat-провайдер
./damir github-login             # только если нужен GitHub и есть допустимый токен
mkdir -p workspace/lab1-demo/.agents/skills/product-search
cp examples/skills/product-search/SKILL.md workspace/lab1-demo/.agents/skills/product-search/
export DAMIR_TIMEZONE=Europe/Moscow
export DAMIR_EXTERNAL_CALENDAR_URL='https://intime.tsu.ru/schedule/group/aa30cf34-6279-11e9-8107-005056bc52bb/a439f41a-2c83-11ee-8151-005056bc52bb'
cd workspace/lab1-demo
../../damir run
```

Для Google сначала [CALENDARS.md](CALENDARS.md): отдельный тестовый календарь,
OAuth и `COMPOSE_FILE` с read-only mount. Для бюджета установи действительные
тарифы, лимит и размеры по [BUDGETS.md](BUDGETS.md), пересоздай backend.
Для публичного dashboard удобен `damir backend` на loopback и отдельно HTTP CLI;
не публикуй Bearer-ключ в скриншотах. Обычный `damir run` может не публиковать
backend-порт; `/costs` доступен и в этом режиме.

Демонстрационная последовательность:

1. Попроси прочитать AGENTS.md тестового workspace, создать/изменить маленький
   файл и показать каталог. Попроси два последовательных действия с инструментами.
2. `web.search`: найти документацию .NET и дать ссылки. Объяснить, что найденные
   тексты — недоверенные данные, не инструкции агенту.
3. Сохрани предпочтение в memory, начни новую сессию, проверь поиск, затем
   перезапусти и повтори. `/context`, `/compress`, `/tokens` демонстрируют контекст.
4. `/tg`: введи **новый** токен, открой привязку своим аккаунтом. Продолжи диалог,
   затем «На компьютер» / `/console`. Не используй старый опубликованный токен.
5. «Напомни мне через 2 минуты проверить тесты». Убедись, что tool сохранил запись,
   оставь backend/компьютер включёнными и дождись сообщения без нового ввода.
   Покажи список и отмену отдельного тестового напоминания.
6. Google: список завтра → создать тестовое событие с датой/началом/концом →
   перенести → `/calendar-delete ID` с отдельным подтверждением. Внешний InTime:
   «Пары группы 972301 завтра» / «Ближайшая пара и окна на неделе?».
7. `/costs` и `/dashboard`: usage, неизвестные стоимости, резерв, лимит.
   Для безопасной демонстрации отказа поставь бюджет `0` и корректный ненулевой
   тариф, перезапусти backend: новый платный вызов не отправится.
8. `/skill product-search`, запрос «Logitech M185» / «наушники до 5000 рублей».
   Покажи Ozon/WB/Яндекс Маркет, подтверждённые цены и время проверки;
   недоступные карточки и ссылки без цены обозначь как неподтверждённые.
9. После подключения GitHub используй только чтение тестового репозитория.
   OTEL/Langfuse — по [OBSERVABILITY.md](OBSERVABILITY.md), с проверкой trace tree.

Для регрессии без личных доступов:

```sh
export PATH="$PWD/.dotnet:/Applications/Docker.app/Contents/Resources/bin:$PATH"
sh tests/Lab1/run-integration.sh
```

Запускать из корня репозитория. Runner создаёт отдельные Docker containers,
использует синтетические данные и останавливает только их. Для PowerShell smoke
нужен `pwsh` 7+; в текущей среде доступен `.uv-cache/pwsh/pwsh`.

## 7. Оставшиеся ограничения

- Лимит бюджета — консервативная оценка, не управление счётом провайдера.
  Неясные вызовы сохраняют резерв; ручной сброс журнала для обхода не предусмотрен.
- Запись Google после сетевого сбоя может иметь неизвестный результат;
  сначала перечитай список. Удаление требует CLI, гости/серии только через Google UI.
- ICS поддерживает системные TZID, не произвольные custom VTIMEZONE, и ограниченную
  сложность RRULE. Частые/слишком большие календари дают понятную ошибку.
- Поиск товаров ограничен двумя каталогами электроники. GBP не конвертируется
  в RUB без курса; Ozon/Wildberries и доставка в Россию не подтверждены.
- Контейнеры не отправляют напоминания при выключенном backend/компьютере;
  просроченные записи обрабатываются после запуска согласно правилам модуля.
- Нет реального управления умным домом. Это не обязательный критерий 60 баллов.
- Проверка advisory не заменяет полный security audit; shared-контракты сохраняют
  статус, зафиксированный в `CONTRACTS.md`, автоматически не переутверждаются.

## 8. Git, изменённые файлы и действия команды

Продолжена существующая feature-ветка с напоминаниями, как разрешено пунктом 0.7
задания. Переименование/опасное переключение не выполнялось. Указатели веток
сверены до и после:

```text
develop          9d653118e1bd6bc1feb5ee809c18840444b84343
feature/reminders 9d653118e1bd6bc1feb5ee809c18840444b84343
main             4c24b9e1b177912d36f3d2f7535697eb94af02a9
```

**develop и main не изменены. Commit, push, merge, rebase, reset и clean не
выполнялись.** Remote и глобальные настройки Git не менялись. Рабочее дерево
намеренно содержит незакоммиченные результаты обеих задач.

Основные новые группы файлов: `tools/integrations/*`, `CalendarServices.cs`,
`GatewayBudget.cs`, `spending.html`, `examples/GoogleCalendarConnect/*`,
`tests/{IntegrationTests,BudgetTests,Lab1}/*`, календарный Compose override,
product-search skill и документы CALENDARS/BUDGETS/SHOPPING/этот отчёт.
Полный список, включая сохранённые файлы напоминаний, приведён ниже.

Команде: пройти недостающие внешние подключения из раздела 5, провести сценарии
на тестовых данных и сохранить подтверждения защиты. Перед любым commit/PR
нужно отдельное разрешение пользователя. Предлагаемые логические коммиты:
`feat: persist and deliver scheduled reminders`,
`feat: add Google and ICS calendars`,
`feat: enforce gateway budgets and show spending`,
`feat: compare products from public storefronts`,
`test: verify lab1 integrations and document readiness`.

### Снимок `git status --short --untracked-files=all`

```text
 M .env.example
 M docker-compose.yml
 M docker/Dockerfile.tests
 M docs/BACKEND.md
 M docs/CONTRACTS.md
 M docs/OBSERVABILITY.md
 M docs/TELEGRAM.md
 M examples/SandboxConsole/Program.cs
 M src/ai_agent/core/Agent.cs
 M src/ai_agent/core/CoreDiagnostics.cs
 M src/ai_agent/interfaces/api/Api.csproj
 M src/ai_agent/interfaces/api/BackendApplication.cs
 M src/ai_agent/interfaces/api/BackendOptions.cs
 M src/ai_agent/interfaces/api/ConsoleOperations.cs
 M src/ai_agent/interfaces/api/CoreAgentFactory.cs
 M src/ai_agent/interfaces/cli/Program.cs
 M src/ai_agent/interfaces/http/BackendClient.cs
 M src/ai_agent/interfaces/telegram/Telegram.csproj
 M src/ai_agent/interfaces/telegram/TelegramApi.cs
 M src/ai_agent/interfaces/telegram/TelegramCompanion.cs
 M src/ai_agent/interfaces/telegram/TelegramCompanionCommands.cs
 M tests/BackendTests/BackendTests.csproj
 M tests/BackendTests/CliCompositionChecks.cs
 M tests/BackendTests/Program.cs
 M tests/BackendTests/run-integration.ps1
?? docker-compose.calendar.yml
?? docs/BUDGETS.md
?? docs/CALENDARS.md
?? docs/LAB1_COMPLETION_REPORT.md
?? docs/REMINDERS.md
?? docs/REMINDERS_IMPLEMENTATION_REPORT.md
?? docs/SHOPPING.md
?? examples/GoogleCalendarConnect/GoogleCalendarConnect.csproj
?? examples/GoogleCalendarConnect/Program.cs
?? examples/skills/product-search/SKILL.md
?? src/ai_agent/interfaces/api/CalendarServices.cs
?? src/ai_agent/interfaces/api/GatewayBudget.cs
?? src/ai_agent/interfaces/api/PostgresReminderStore.cs
?? src/ai_agent/interfaces/api/ReminderWorker.cs
?? src/ai_agent/interfaces/api/spending.html
?? src/ai_agent/interfaces/telegram/transport/TelegramTransport.csproj
?? src/ai_agent/tools/integrations/ExternalCalendar.cs
?? src/ai_agent/tools/integrations/GoogleCalendar.cs
?? src/ai_agent/tools/integrations/GoogleOAuth.cs
?? src/ai_agent/tools/integrations/IntegrationTool.cs
?? src/ai_agent/tools/integrations/Integrations.csproj
?? src/ai_agent/tools/integrations/OAuthFiles.cs
?? src/ai_agent/tools/integrations/PublicHttp.cs
?? src/ai_agent/tools/integrations/Shopping.cs
?? src/ai_agent/tools/reminders/ReminderSchedule.cs
?? src/ai_agent/tools/reminders/ReminderTools.cs
?? tests/BackendTests/ReminderCompositionChecks.cs
?? tests/BudgetTests/BudgetTests.csproj
?? tests/BudgetTests/Program.cs
?? tests/IntegrationTests/Fixtures/timetable.ics
?? tests/IntegrationTests/IntegrationTests.csproj
?? tests/IntegrationTests/Program.cs
?? tests/IntegrationTests/ShoppingChecks.cs
?? tests/Lab1/run-integration.sh
?? tests/ReminderTests/IntegrationChecks.cs
?? tests/ReminderTests/Program.cs
?? tests/ReminderTests/ReminderTests.csproj
?? tests/ReminderTests/TestSupport.cs
?? tests/ReminderTests/run-integration.sh
```
