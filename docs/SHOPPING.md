# Поиск товаров

`shopping.search` использует существующий `IProductSource` и вызывается как
native tool через общий Agent Loop. В стандартном сценарии подключены Ozon и
Wildberries через read-only JSON API провайдера API.SH. HTML-карточки, cookies,
вход в аккаунт, покупки и обход CAPTCHA не используются.

Для подключения нужен внешний ключ `APISH_API_KEY`. Ключ читается только
процессом интеграции из окружения и не передаётся модели. Если ключ не задан,
источники явно возвращают `unavailable_or_rate_limited`; это не означает, что
товар отсутствует на площадке.

Аргументы инструмента: `query` (2–200 символов), `currency=RUB` и необязательный
`maximum_price` строкой с десятичной точкой. Результат содержит название,
вариант, площадку, ссылку, цену, валюту, наличие, `checked_at` и `verification`.
Цена подтверждена только для `verification=apish_api_public_catalog`.
Условия скидки сохраняются отдельно в `price_condition`; разные модели и
варианты не объединяются.

API.SH документирует отдельные endpoints поиска:

- `GET https://api.api.sh/ozon/v1/search`;
- `GET https://api.api.sh/wildberries/v1/search`.

На каждый источник действует кэш на 5 минут и локальное ограничение частоты.
Для временных ответов API.SH (`408`, `429`, `502`, `503`, `504`) выполняются
до двух повторов с учётом `Retry-After`, но CAPTCHA и постоянные ограничения не
обходятся.
Ответ и ошибки провайдера нормализуются в общий контракт `ProductOffer`, а отказ
одной площадки не скрывает результаты другой.

Яндекс Маркет пока не входит в новый API.SH-сценарий: его seller API не является
универсальным поиском пользовательского каталога. Подключение отдельного
провайдера для него — следующий этап, а не заявленная готовая функциональность.

Навык: `examples/skills/product-search/SKILL.md`. Скопируй его в
`.agents/skills/product-search/SKILL.md` тестового workspace и выбери
`/skill product-search`. Инструмент работает и без навыка.

Проверки:

```text
dotnet build src/ai_agent/tools/integrations/Integrations.csproj
dotnet run --project tests/IntegrationTests/IntegrationTests.csproj
dotnet run --project tests/IntegrationTests/IntegrationTests.csproj -- --live-apish-shopping
```

Последняя команда требует `APISH_API_KEY` и является отдельной live-проверкой.
Прежние Shopify и public-card адаптеры оставлены для совместимости и регрессии,
но исключены из стандартного сценария.
