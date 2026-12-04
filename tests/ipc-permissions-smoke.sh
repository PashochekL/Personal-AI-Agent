#!/bin/sh
set -eu
# Build docker/Dockerfile.shell-sandbox before running this Docker-only check.
test_image=${DAMIR_SANDBOX_TEST_IMAGE:-personal-ai-agent-shell-sandbox}
container_id=
trap 'if [ -n "$container_id" ]; then docker stop "$container_id" >/dev/null 2>&1 || true; fi' EXIT
for broker in 0 1; do
  container_id=$(docker run -d --rm --network none --read-only --cap-drop ALL \
    --security-opt no-new-privileges:true \
    --tmpfs /ipc:uid=65532,gid=65532 --tmpfs /workspace:uid=65532,gid=65532 \
    --tmpfs /tmp:uid=65532,gid=65532 -e DAMIR_GITHUB_MCP="$broker" "$test_image")
  socket=/ipc/sandbox.sock
  if [ "$broker" = 1 ]; then socket=/ipc/mcp.sock; fi
  for attempt in 1 2 3 4 5 6 7 8 9 10; do
    if docker exec "$container_id" test -S "$socket"; then break; fi
    sleep 1
  done
  docker exec "$container_id" test -S "$socket"
  # The normal backend UID and a different UID sharing the IPC group must work.
  for identity in 65532:65532 501:65532; do
    docker exec -i --user "$identity" -e HOME=/tmp "$container_id" \
      pwsh -NoLogo -NoProfile -NonInteractive -File /dev/stdin < tests/ipc-permissions-smoke.ps1
  done
  docker exec -i --user 502:20 -e HOME=/tmp -e EXPECT_IPC_DENIED=1 "$container_id" \
    pwsh -NoLogo -NoProfile -NonInteractive -File /dev/stdin < tests/ipc-permissions-smoke.ps1
  docker stop "$container_id" >/dev/null
  container_id=
done
printf '%s\n' 'Shell and MCP IPC: owner/group accepted, unrelated UID denied'
