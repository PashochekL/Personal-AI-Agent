#!/bin/sh
# Dedicated synthetic databases only. Real Telegram and LLM are never contacted.
set -eu
cd "$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd -P)"
if [ -x .dotnet/dotnet ]; then PATH="$PWD/.dotnet:$PATH"; export PATH; fi
command -v dotnet >/dev/null
export DOTNET_CLI_HOME="$PWD/.dotnet" NUGET_PACKAGES="$PWD/.uv-cache/nuget" DOTNET_CLI_TELEMETRY_OPTOUT=1
export DAMIR_OBSERVABILITY_ENABLED=0 TELEGRAM_BOT_TOKEN='' DAMIR_TELEGRAM_AUTO_OPEN=0
pg_container=''; redis_container=''
cleanup() {
    if [ -n "$redis_container" ]; then docker stop --time 5 "$redis_container" >/dev/null 2>&1 || true; fi
    if [ -n "$pg_container" ]; then docker stop --time 5 "$pg_container" >/dev/null 2>&1 || true; fi
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
if [ -z "${DAMIR_BACKEND_TEST_DATABASE_URL:-}" ] && [ -z "${DAMIR_BACKEND_TEST_REDIS:-}" ]; then
    command -v docker >/dev/null
    prefix="damir-lab1-check-$(openssl rand -hex 6)"
    password=$(openssl rand -hex 24)
    docker run --rm -d --name "$prefix-pg" --label personal-ai-agent.lab1-test=1 --memory=256m \
        -e POSTGRES_USER=reminder_test -e POSTGRES_DB=reminder_test -e "POSTGRES_PASSWORD=$password" \
        -p 127.0.0.1::5432 pgvector/pgvector:0.8.7-pg17-bookworm@sha256:b513c48566e4777cd3370451400000c78eda6a08131d68f4c31d4a76f27bd8fd >/dev/null
    pg_container="$prefix-pg"
    docker run --rm -d --name "$prefix-redis" --label personal-ai-agent.lab1-test=1 --memory=64m \
        -p 127.0.0.1::6379 redis:7-alpine@sha256:7f7d30b7fdd09467bac58198a1f166dd69789d348d4fe859cccb20e0cf287fbe >/dev/null
    redis_container="$prefix-redis"
    attempt=0
    until docker exec "$pg_container" pg_isready -U reminder_test -d reminder_test >/dev/null 2>&1; do
        attempt=$((attempt + 1)); [ "$attempt" -lt 60 ] || { printf '%s\n' 'Test PostgreSQL did not become ready.' >&2; exit 1; }
        sleep 1
    done
    pg_port=$(docker port "$pg_container" 5432/tcp | awk -F: '{print $NF}')
    redis_port=$(docker port "$redis_container" 6379/tcp | awk -F: '{print $NF}')
    DAMIR_BACKEND_TEST_DATABASE_URL="Host=127.0.0.1;Port=$pg_port;Database=reminder_test;Username=reminder_test;Password=$password"
    DAMIR_BACKEND_TEST_REDIS="127.0.0.1:$redis_port"
elif [ -z "${DAMIR_BACKEND_TEST_DATABASE_URL:-}" ] || [ -z "${DAMIR_BACKEND_TEST_REDIS:-}" ]; then
    printf '%s\n' 'Set both DAMIR_BACKEND_TEST_DATABASE_URL and DAMIR_BACKEND_TEST_REDIS for dedicated test services, or leave both unset for Docker.' >&2
    exit 1
fi
export DAMIR_BACKEND_TEST_DATABASE_URL DAMIR_BACKEND_TEST_REDIS
export DAMIR_REMINDER_TEST_DATABASE_URL="$DAMIR_BACKEND_TEST_DATABASE_URL"
export DAMIR_MEMORY_TEST_DATABASE_URL="$DAMIR_BACKEND_TEST_DATABASE_URL"
export DAMIR_GOOGLE_AUTH_FILE='' DAMIR_EXTERNAL_CALENDAR_URL='' DAMIR_BUDGET_USD='' DAMIR_MODEL_PRICES_JSON='{}'
export DAMIR_BUDGET_MAX_INPUT=131072 DAMIR_BUDGET_MAX_OUTPUT=4096
unset DAMIR_MEMORY_TEST_EMBEDDING_URL DAMIR_MEMORY_TEST_EMBEDDING_KEY
for suite in ContractTests CoreTests CliTests TelegramTests ObservabilityTests IntegrationTests BudgetTests MemoryTests ReminderTests; do
    dotnet run --disable-build-servers -p:UseSharedCompilation=false --project "tests/$suite/$suite.csproj"
done
dotnet run --disable-build-servers --project tests/BackendTests/BackendTests.csproj
