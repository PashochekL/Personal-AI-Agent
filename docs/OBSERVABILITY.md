# Наблюдаемость Дамира

Обычные CLI и Telegram используют backend с JSON-логами задач. При включении
наблюдаемости backend отправляет OpenTelemetry-трассы и метрики по OTLP/HTTP
protobuf. Локальный профиль также поднимает Grafana, Tempo, Prometheus, Loki
и Grafana Alloy: Grafana становится единым UI для traces, metrics и logs.
По умолчанию экспорт выключен.

## Что записывается

- HTTP-метод, шаблон маршрута и код ответа. Путь с конкретным ID, query,
  заголовки, IP и тело запроса не записываются.
- Выполнение задачи: task_id, статус и длительность. Сессия представлена
  SHA-256 от owner/project/session, исходные Telegram ID и имена не отправляются.
  Это псевдонимизация для корреляции, не гарантия анонимности.
- Вызовы модели: имя модели, длительность и фактические входные/выходные токены,
  если шлюз их вернул. Неизвестный расход не заменяется выдуманным значением.
- Инструменты: длительность, результат и имя известного встроенного инструмента.
  Для неизвестных имён используются категории `custom`, `mcp` или `unknown`.

Сообщения, ответы модели, содержимое файлов, команды shell, аргументы и результаты
инструментов, исключения с текстом провайдера и секреты не включаются в трассы.
`tracestate` удаляется перед экспортом. Автоматическая инструментация HTTP-клиента,
SQL и захват тела запросов не включены. JSON-логи Worker содержат идентификаторы
задачи/сессии и, при наличии, TraceId и SpanId. Тексты диалогов в них не пишутся.

## Сквозная трасса

```text
http.request POST /tasks
  └─ task.execute (Worker)
       └─ agent.run (Core)
            ├─ llm.complete
            ├─ tool.execute
            └─ llm.complete
```

При принятии новой задачи текущий W3C `traceparent` сохраняется в nullable-столбце
`damir_api_tasks.traceparent`. Worker читает его с проверкой owner/project.
Связь сохраняется после очереди и перезапуска backend. Повтор с прежним
Idempotency-Key сохраняет исходный контекст; старым задачам без traceparent
назначается новая трасса при выполнении. Тела HTTP DTO и контракты shared
не менялись. Контекст tracing не используется как авторизация.

Типы Langfuse: `agent`, `generation` и `tool`. Task ID, псевдоним сессии и имя
трассы передаются дочерним spans без помещения пользовательских данных в baggage.
Запросы проверки статуса — отдельные HTTP-spans; исходная задача связывается
с запросом приёма, а не с каждым последующим polling-запросом.

## Локальная проверка

Windows, PowerShell из папки репозитория:

```powershell
$env:DAMIR_OBSERVABILITY_ENABLED = '1'
$env:DAMIR_OTEL_ENDPOINT = 'http://otel-collector:4318'
$env:DAMIR_GRAFANA_ADMIN_PASSWORD = 'change-me-locally'
New-Item -ItemType Directory -Force workspace/lab1-demo | Out-Null
Set-Location workspace/lab1-demo
..\..\damir.cmd telegram
```

macOS, Terminal из папки репозитория:

```sh
export DAMIR_OBSERVABILITY_ENABLED=1
export DAMIR_OTEL_ENDPOINT=http://otel-collector:4318
export DAMIR_GRAFANA_ADMIN_PASSWORD=change-me-locally
mkdir -p workspace/lab1-demo
cd workspace/lab1-demo
../../damir telegram
```

Вместо `telegram` можно использовать обычный запуск CLI или `backend`.
Launcher автоматически поднимет Collector, если включён экспорт и в окружении
задан именно `http://otel-collector:4318` (допустим завершающий `/`).
После запуска открой `http://127.0.0.1:3000` и войди с локальными учётными данными
Grafana из `.env` (`DAMIR_GRAFANA_ADMIN_USER` и `DAMIR_GRAFANA_ADMIN_PASSWORD`).
Dashboard `Damir Overview` provisioned автоматически. В нём доступны базовые
графики задач, длительности, токенов и последние логи контейнеров; из лога с
`TraceId` можно перейти к trace в Tempo, а из trace — к связанным логам.
Метрики отправляются в Collector и сохраняются в Prometheus. Collector и Alloy
доступны только в Docker-сети, наружу публикуется только Grafana.

Профиль `observability` не запускается при обычной работе без настройки экспорта.
Grafana и хранилища остаются общей инфраструктурой после остановки CLI/бота, как
PostgreSQL и шлюз. Для выключения экспорта задай `DAMIR_OBSERVABILITY_ENABLED=0`
и перезапусти backend. Свой Collector можно подключить через другой базовый OTLP
URL; launcher автоматически поднимает локальный стек только для
`http://otel-collector:4318`.

## Langfuse

Потребуется проект в существующем Langfuse Cloud либо собственном Langfuse.
Развёртывание сервера Langfuse не входит в этот этап. Отдельный Collector для
отправки в Langfuse не требуется.

В окружении процесса, запускающего Дамира, задай:

| Переменная | Значение |
| --- | --- |
| `DAMIR_OBSERVABILITY_ENABLED` | `1` |
| `DAMIR_LANGFUSE_ENDPOINT` | Базовый URL, например `https://cloud.langfuse.com/api/public/otel` |
| `LANGFUSE_PUBLIC_KEY` | Public key проекта Langfuse |
| `LANGFUSE_SECRET_KEY` | Secret key проекта Langfuse |
| `DAMIR_OTEL_ENDPOINT` | Пусто для одного Langfuse; адрес своего Collector для параллельного экспорта |

В PowerShell 7 секрет можно задать без записи значения в историю команды:

```powershell
$env:LANGFUSE_SECRET_KEY = Read-Host 'Secret key проекта Langfuse' -MaskInput
```

Сохраняй ключи локально, вне Git. `.env.example` содержит только пустые образцы;
сама C#-программа `.env` не загружает. Для описанного автоматического старта
локального Collector настройки должны быть переменными окружения launcher.

Экспортёр добавляет `/v1/traces` к базовому Langfuse URL и использует Basic Auth
с ключами проекта и `x-langfuse-ingestion-version: 4`. Ключи отправляются только
экспортёру Langfuse; generic Collector их не получает, HTTP-redirect запрещён.
Endpoint не должен содержать credentials, query или fragment.
Схема соответствует [официальной OTLP-интеграции Langfuse](https://langfuse.com/integrations/native/opentelemetry).

## Настройки и ограничения

`DAMIR_TRACE_SAMPLE_RATIO` — число от 0 до 1, по умолчанию 1. Применяется
parent-based sampling; решение уже известного родителя сохраняется.
Значение 0 отключает запись новых корневых трасс, но не метрики.
Метрики имеют ограниченный набор меток, task/session ID в метки не попадают.

Экспорт выполняется в фоне с очередью до 1024 spans, пакетами до 128,
интервалом около секунды и таймаутом запроса 3 секунды. При недоступном приёмнике
задача продолжает выполняться; телеметрия может теряться. Она не является
журналом аудита или основанием для повтора инструмента.

Измеряются `damir.task.completed`, `damir.task.duration`, `damir.llm.calls`,
`damir.llm.tokens`, `damir.llm.duration`, `damir.tool.completed` и
`damir.tool.duration`. LLM calls and token metrics carry a bounded `model` label;
LLM calls also carry `status` (`completed`, `failed`, `cancelled`).
Денежные бюджеты, журнал стоимости Responses/compaction/embeddings и локальный
дашборд `/dashboard` реализованы в общем backend: см. [BUDGETS.md](BUDGETS.md).
Grafana дополнительно показывает оценочную стоимость, накопленные резервы,
неизвестные по цене вызовы и разбивку по модели/типу операции. Накопленный резерв
не следует путать с текущим остатком незавершённых резервов из `/dashboard`.
Эти Prometheus-метрики начинают
собираться после запуска обновлённого backend; исторические строки PostgreSQL
по-прежнему доступны в `/dashboard`.
Дополнительные spans `gateway.billing` и `gateway.embedding` содержат статус
учёта и оценку `damir.cost.estimated_usd`, без текстов и тел ответов.
Оценка стоимости в Langfuse зависит от его каталога моделей; это не фактический
счёт провайдера. Прямая старая демонстрационная консоль `examples/SandboxConsole`
не инструментирована и отказывается запускаться с включённым денежным бюджетом;
для защиты лабораторной используй общий backend и HTTP CLI.

## Проверки

- `dotnet run --project tests/ObservabilityTests/ObservabilityTests.csproj`:
  настоящая передача OTLP на локальный HTTP-сервер, схема Langfuse с синтетическими
  ключами, метрики, скрытие содержимого, ошибки/отмена, отказ и redirect экспортёра.
- `pwsh -NoProfile -File tests/BackendTests/run-integration.ps1`:
  настоящий PostgreSQL/Redis, сохранение контекста при приёме, продолжение после
  перезапуска, идемпотентность, изоляция и совместимость остального backend.
- `docker build -f docker/Dockerfile.tests -t personal-ai-agent-tests .`:
  общий автономный набор, включая тесты наблюдаемости и Unix launcher.

Живой проект Langfuse и настоящая модель в этих проверках не используются.
После настройки своего Langfuse нужно вручную проверить появление одной трассы
с дочерними вызовами модели и инструмента.
