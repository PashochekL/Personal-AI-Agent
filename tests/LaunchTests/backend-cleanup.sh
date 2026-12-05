#!/bin/sh
set -eu
repo=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd -P)
fixture=$(mktemp -d)
trap 'rm -rf -- "$fixture"' EXIT
mkdir -p "$fixture/project/config" "$fixture/bin" "$fixture/workspace"
sed 's/\r$//' "$repo/damir" > "$fixture/project/damir"
cp "$repo/config/litellm.yaml" "$fixture/project/config/litellm.yaml"
cat > "$fixture/bin/uname" <<'MOCK'
#!/bin/sh
printf 'Linux\n'
MOCK
cat > "$fixture/bin/docker" <<'MOCK'
#!/bin/sh
set -eu
case "$*" in
  *'run -d'*' --name '*' backend')
    take_name=0
    for arg in "$@"; do
      if [ "$take_name" = 1 ]; then printf '%s\n' "$arg" > "$TEST_STATE/backend-name"; break; fi
      if [ "$arg" = --name ]; then take_name=1; fi
    done
    # Compose --build can emit build progress on stdout before the container ID.
    printf 'Compose build progress\n#1 DONE 0.1s\nsynthetic-backend-id\n'
    ;;
  'compose run -d --rm --no-deps shell-sandbox') printf 'synthetic-shell-id\n' ;;
  'compose run --no-deps --rm --build cli') exit "${TEST_CLI_EXIT:-0}" ;;
  'stop --time 40 '*)
    [ "$#" = 4 ] && [ "$4" = "$(cat "$TEST_STATE/backend-name")" ] || exit 55
    printf 'stopped\n' >> "$TEST_STATE/stopped"
    ;;
esac
MOCK
chmod +x "$fixture/bin/"*
export PATH="$fixture/bin:$PATH" TEST_STATE="$fixture"
export DAMIR_TIMEZONE=UTC DAMIR_MEMORY_ENABLED=0 DAMIR_GITHUB_TOKEN=
cd "$fixture/workspace"
sh "$fixture/project/damir" run > "$fixture/output" 2>&1
[ "$(cat "$fixture/stopped")" = stopped ]
: > "$fixture/stopped"
result=0
TEST_CLI_EXIT=7 sh "$fixture/project/damir" run > "$fixture/output" 2>&1 || result=$?
[ "$result" = 7 ]
[ "$(cat "$fixture/stopped")" = stopped ]
printf 'Unix backend cleanup with noisy Compose output checks passed\n'
