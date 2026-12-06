#requires -Version 7.0
# Disposable databases contain synthetic data only. No project volumes or model calls.
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$prefix = 'damir-defense-check-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$containers = [Collections.Generic.List[string]]::new()
$session = '11111111111111111111111111111111'
$image = 'pgvector/pgvector:0.8.7-pg17-bookworm@sha256:b513c48566e4777cd3370451400000c78eda6a08131d68f4c31d4a76f27bd8fd'
function Sql([string] $Container, [string] $Database, [string] $Text) {
    $result = $Text | & docker exec -i $Container psql -X -q -A -t -v ON_ERROR_STOP=1 -U damir -d $Database
    if ($LASTEXITCODE -ne 0) { throw 'Fixture SQL failed.' }
    return $result
}
try {
    foreach ($service in @('postgres', 'memory-db')) {
        $name = "$prefix-$service"
        $containers.Add($name)
        $database = if ($service -eq 'postgres') { 'damir' } else { 'damir_memory' }
        $password = [Guid]::NewGuid().ToString('N')
        $null = & docker run --rm -d --name $name --memory 256m `
            --label "com.docker.compose.project=$prefix" --label "com.docker.compose.service=$service" `
            -e POSTGRES_USER=damir -e "POSTGRES_DB=$database" -e "POSTGRES_PASSWORD=$password" $image
        if ($LASTEXITCODE -ne 0) { throw 'Could not create fixture database.' }
        $ready = $false
        for ($i = 0; $i -lt 60; $i++) {
            & docker exec $name pg_isready -U damir -d $database *> $null
            if ($LASTEXITCODE -eq 0) { $ready = $true; break }
            Start-Sleep -Milliseconds 500
        }
        if (-not $ready) { throw 'Fixture database did not start.' }
    }
    $history = "$prefix-postgres"; $memory = "$prefix-memory-db"
    $null = Sql $history 'damir' @'
CREATE TABLE damir_api_sessions(session_id text, owner_id text, project_id text, input_channel text, client_name text);
CREATE TABLE damir_api_tasks(task_id text, session_id text, sequence bigint, status text, cancel_requested boolean, selection text, created_at timestamptz);
CREATE TABLE damir_demo_history(session_id text, messages jsonb);
CREATE TABLE damir_demo_summaries(session_id text, summary text);
CREATE TABLE damir_demo_context(session_id text, prefer_summary boolean);
CREATE TABLE damir_telegram_companion(session_id text, bot_id bigint, user_id bigint, confirmed_lease text, lease text, update_offset bigint, pending_task text, next_part int, pending_operation text);
CREATE TABLE damir_telegram_files(session_id text, filename text, content bytea);
INSERT INTO damir_api_sessions VALUES ('11111111111111111111111111111111', 'demo-owner', 'demo-project', 'console', 'defense');
INSERT INTO damir_api_tasks VALUES ('task', '11111111111111111111111111111111', 1, 'COMPLETED', false, '{}', now());
INSERT INTO damir_demo_history VALUES ('11111111111111111111111111111111',
  '[{"role":"user","content":"DEMO_HISTORY"},{"role":"assistant","tool_calls":[{"name":"memory.save"}]},{"role":"tool","tool_call_id":"call-1","content":"saved"}]');
INSERT INTO damir_demo_history VALUES ('another-session', '[{"role":"user","content":"FOREIGN_HISTORY_MUST_NOT_APPEAR"}]');
INSERT INTO damir_demo_summaries VALUES ('11111111111111111111111111111111', 'summary');
INSERT INTO damir_demo_context VALUES ('11111111111111111111111111111111', true);
INSERT INTO damir_telegram_companion VALUES ('11111111111111111111111111111111', 123, 456, 'SECRET_LEASE', 'SECRET_LEASE', 1, null, 0, 'chat');
'@
    $null = Sql $memory 'damir_memory' @'
CREATE EXTENSION vector;
CREATE TABLE damir_memories(owner_id text, project_id text, memory_key text, content text, embedding_model text, embedding vector, created_at timestamptz DEFAULT now(), updated_at timestamptz DEFAULT now());
INSERT INTO damir_memories(owner_id, project_id, memory_key, content, embedding_model, embedding) VALUES
  ('demo-owner', 'demo-project', 'defense.drink', 'DEMO_FACT', 'synthetic-3d', '[0,1,0]'),
  ('another-owner', 'demo-project', 'defense.drink', 'FOREIGN_SCOPE_MUST_NOT_APPEAR', 'synthetic-3d', '[0,1,0]'),
  ('demo-owner', 'another-project', 'defense.drink', 'FOREIGN_SCOPE_MUST_NOT_APPEAR', 'synthetic-3d', '[0,1,0]'),
  ('demo-owner', 'demo-project', 'defense.''quoted', 'QUOTED_KEY_FACT', 'synthetic-3d', '[0,1,0]');
'@
    $script = Join-Path $repo 'scripts/defense/inspect.ps1'
    $output = (& $script -SessionId $session -HistoryContainer $history) -join "`n"
    if ($output -notmatch 'DEMO_HISTORY' -or $output -notmatch 'DEMO_FACT' -or $output -notmatch 'memory.save' `
        -or $output -match 'FOREIGN_|SECRET_LEASE') { throw 'Selected session/scope output is incorrect or leaks unrelated data.' }
    $quoted = (& $script -SessionId $session -HistoryContainer $history -MemoryContainer $memory -MemoryKey "defense.'quoted") -join "`n"
    if ($quoted -notmatch 'QUOTED_KEY_FACT') { throw 'psql literal quoting failed.' }
    $rejected = $false
    try { $null = & $script -SessionId ('2' * 32) -HistoryContainer $history -MemoryContainer $memory }
    catch { $rejected = $_.Exception.Message -like 'Session not found*' }
    if (-not $rejected) { throw 'Unknown session was not rejected.' }
    if ((Sql $memory 'damir_memory' 'SELECT count(*) FROM damir_memories;') -ne '4' `
        -or (Sql $history 'damir' 'SELECT count(*) FROM damir_demo_history;') -ne '2') { throw 'Inspection changed fixture rows.' }
    Write-Output 'Defense inspection checks passed: real psql/pgvector, Compose discovery, session and scope isolation, quoted key, hidden lease, missing session, unchanged rows.'
} finally {
    if ($prefix -notmatch '^damir-defense-check-[a-f0-9]{12}$') { throw 'Invalid fixture prefix.' }
    foreach ($container in $containers) {
        if (-not $container.StartsWith($prefix + '-', [StringComparison]::Ordinal)) { throw 'Invalid fixture container.' }
        & docker stop --timeout 10 $container *> $null
    }
}
