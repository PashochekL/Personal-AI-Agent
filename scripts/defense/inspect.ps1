#requires -Version 7.0
<# Shows only the selected demonstration session and memory key. All SQL is read-only. #>
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{32}$')][string] $SessionId,
    [ValidateLength(1, 128)][string] $MemoryKey = 'defense.drink',
    [ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_.-]*$')][string] $HistoryContainer,
    [ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_.-]*$')][string] $MemoryContainer
)
$ErrorActionPreference = 'Stop'

function Find-Container([string] $Service, [string] $Project) {
    $arguments = @('ps', '--filter', "label=com.docker.compose.service=$Service", '--format', '{{.Names}}')
    if ($Project) { $arguments += @('--filter', "label=com.docker.compose.project=$Project") }
    $names = @(& docker @arguments)
    if ($LASTEXITCODE -ne 0) { throw 'Docker is unavailable. Start Docker Desktop.' }
    if ($names.Count -ne 1) { throw "Expected one running $Service container; specify -HistoryContainer and -MemoryContainer explicitly." }
    return $names[0]
}

function Read-Sql([string] $Container, [string] $Database, [string] $Sql, [string[]] $Variables, [switch] $Scalar) {
    $arguments = @('exec', '-i', $Container, 'psql', '-X', '-U', 'damir', '-d', $Database,
        '-v', 'ON_ERROR_STOP=1', '-P', 'pager=off')
    if ($Scalar) { $arguments += @('-A', '-t', '-q') }
    foreach ($variable in $Variables) { $arguments += @('-v', $variable) }
    # psql variable quoting (:'name') handles SQL literals; no shell-built SQL.
    $output = $Sql | & docker @arguments
    if ($LASTEXITCODE -ne 0) { throw "Could not read demonstration data from $Database." }
    return $output
}

if (-not $HistoryContainer) { $HistoryContainer = Find-Container 'postgres' '' }
$scopeSql = @'
BEGIN READ ONLY;
SELECT json_build_object('owner', owner_id, 'project', project_id)::text
FROM damir_api_sessions WHERE session_id = :'session_id';
ROLLBACK;
'@
$scopeJson = Read-Sql $HistoryContainer 'damir' $scopeSql @("session_id=$SessionId") -Scalar
if (-not $scopeJson) { throw 'Session not found in the selected backend database. Use /session in the demonstration CLI.' }
$scope = $scopeJson | ConvertFrom-Json

if (-not $MemoryContainer) {
    $project = & docker inspect --format '{{ index .Config.Labels "com.docker.compose.project" }}' $HistoryContainer
    if ($LASTEXITCODE -ne 0 -or -not $project) { throw 'Specify -MemoryContainer for a non-Compose database.' }
    $MemoryContainer = Find-Container 'memory-db' $project.Trim()
}

Write-Output '=== Session, durable tasks, history, summaries and Telegram state ==='
$historySql = @'
BEGIN READ ONLY;
SELECT session_id, owner_id, project_id, input_channel, client_name
FROM damir_api_sessions WHERE session_id = :'session_id';
SELECT task_id, sequence, status, cancel_requested, selection, created_at
FROM damir_api_tasks WHERE session_id = :'session_id' ORDER BY sequence DESC LIMIT 10;
SELECT jsonb_array_length(messages) AS stored_messages
FROM damir_demo_history WHERE session_id = :'session_id';
SELECT item.ordinality AS position, item.message->>'role' AS role,
    left(item.message->>'content', 300) AS content,
    item.message->>'tool_call_id' AS tool_call_id,
    (SELECT string_agg(call->>'name', ', ')
     FROM jsonb_array_elements(COALESCE(item.message->'tool_calls', '[]'::jsonb)) call) AS called_tools
FROM damir_demo_history h,
    LATERAL jsonb_array_elements(h.messages) WITH ORDINALITY AS item(message, ordinality)
WHERE h.session_id = :'session_id' ORDER BY item.ordinality DESC LIMIT 12;
SELECT count(*) AS cached_summaries FROM damir_demo_summaries WHERE session_id = :'session_id';
SELECT prefer_summary FROM damir_demo_context WHERE session_id = :'session_id';
SELECT bot_id, user_id IS NOT NULL AS account_bound,
    COALESCE(confirmed_lease = lease, false) AS current_run_confirmed,
    update_offset, pending_task, next_part, pending_operation
FROM damir_telegram_companion WHERE session_id = :'session_id';
SELECT filename, octet_length(content) AS queued_bytes
FROM damir_telegram_files WHERE session_id = :'session_id';
ROLLBACK;
'@
Read-Sql $HistoryContainer 'damir' $historySql @("session_id=$SessionId")

Write-Output '=== One long-term fact in the same owner/project scope ==='
$memorySql = @'
BEGIN READ ONLY;
SELECT owner_id, project_id, memory_key, content, embedding_model,
    vector_dims(embedding) AS dimensions, created_at, updated_at
FROM damir_memories
WHERE owner_id = :'owner_id' AND project_id = :'project_id' AND memory_key = :'memory_key';
ROLLBACK;
'@
Read-Sql $MemoryContainer 'damir_memory' $memorySql @("owner_id=$($scope.owner)", "project_id=$($scope.project)", "memory_key=$MemoryKey")
