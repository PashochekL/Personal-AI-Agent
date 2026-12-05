#!/bin/sh
# Synthetic fixtures only: no Docker daemon, credentials or network.
set -eu
repo=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd -P)
fixture=$(mktemp -d)
fixture=$(CDPATH= cd -- "$fixture" && pwd -P)
trap 'rm -rf -- "$fixture"' EXIT
mkdir -p "$fixture/damir/config" "$fixture/damir/.uv-cache/child" "$fixture/bin" "$fixture/damir/workspace/demo" "$fixture/other"
sed 's/\r$//' "$repo/damir" > "$fixture/damir/damir"
cp "$repo/config/litellm.yaml" "$fixture/damir/config/litellm.yaml"
printf 'synthetic-secret-not-real\n' > "$fixture/damir/.uv-cache/damir-backend-key"
chmod 600 "$fixture/damir/.uv-cache/damir-backend-key"
cat > "$fixture/bin/docker" <<'MOCK'
#!/bin/sh
printf '%s\n' "$*" >> "$SECURITY_CALL_LOG"
if [ -n "${DAMIR_WORKSPACE:-}" ] && [ -r "$DAMIR_WORKSPACE/.uv-cache/damir-backend-key" ]; then
  printf 'runtime secret exposed by workspace mount\n' >> "$SECURITY_EXPOSURE_LOG"
fi
case "$*" in *'run -d'*) printf 'synthetic-container\n';; esac
MOCK
printf '#!/bin/sh\nprintf "Linux\\n"\n' > "$fixture/bin/uname"
chmod +x "$fixture/bin/"*
export PATH="$fixture/bin:$PATH" DAMIR_TIMEZONE=UTC DAMIR_MEMORY_ENABLED=0
export SECURITY_CALL_LOG="$fixture/calls" SECURITY_EXPOSURE_LOG="$fixture/exposure"
unset DAMIR_WORKSPACE DAMIR_GITHUB_TOKEN DAMIR_SESSION_ID DAMIR_MEMORY_PROJECT
for directory in "$fixture/damir" "$fixture" "$fixture/damir/.uv-cache" "$fixture/damir/.uv-cache/child"; do
  cd "$directory"
  for command in run backend telegram; do
    : > "$SECURITY_CALL_LOG"
    if sh "$fixture/damir/damir" "$command" > "$fixture/output" 2>&1; then
      printf 'FAIL: unsafe workspace accepted (%s)\n' "$command" >&2
      [ ! -s "$SECURITY_EXPOSURE_LOG" ] || cat "$SECURITY_EXPOSURE_LOG" >&2
      exit 1
    fi
    [ ! -s "$SECURITY_CALL_LOG" ]
    grep -q 'workspace' "$fixture/output"
  done
done
ln -s "$fixture/damir" "$fixture/link"
cd "$fixture/link"
if sh "$fixture/damir/damir" run > "$fixture/output" 2>&1; then exit 1; fi
[ ! -s "$SECURITY_CALL_LOG" ]
for directory in "$fixture/damir/workspace/demo" "$fixture/other"; do
  cd "$directory"
  sh "$fixture/damir/damir" run > "$fixture/output" 2>&1
done
[ ! -s "$SECURITY_EXPOSURE_LOG" ]
cd "$fixture/damir"
sh ./damir login > "$fixture/output" 2>&1
grep -q 'entrypoint python gateway' "$SECURITY_CALL_LOG"
mv "$fixture/damir/.uv-cache" "$fixture/private-state"
ln -s "$fixture/private-state" "$fixture/damir/.uv-cache"
cd "$fixture/private-state/child"
: > "$SECURITY_CALL_LOG"
if sh "$fixture/damir/damir" run > "$fixture/output" 2>&1; then exit 1; fi
[ ! -s "$SECURITY_CALL_LOG" ]
printf 'Workspace secret isolation checks passed\n'
