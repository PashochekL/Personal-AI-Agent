$ErrorActionPreference = 'Stop'
$mcp = $env:DAMIR_GITHUB_MCP -eq '1'
$path = if ($mcp) { '/ipc/mcp.sock' } else { '/ipc/sandbox.sock' }
$socket = [System.Net.Sockets.Socket]::new([System.Net.Sockets.AddressFamily]::Unix, [System.Net.Sockets.SocketType]::Stream, [System.Net.Sockets.ProtocolType]::Unspecified)
try {
    try { $socket.Connect([System.Net.Sockets.UnixDomainSocketEndPoint]::new($path)) }
    catch {
        $cause = $_.Exception
        while ($null -ne $cause.InnerException) { $cause = $cause.InnerException }
        if ($env:EXPECT_IPC_DENIED -eq '1' -and $cause -is [System.Net.Sockets.SocketException] -and $cause.SocketErrorCode -eq [System.Net.Sockets.SocketError]::AccessDenied) {
            Write-Output 'Unrelated UID denied as expected'
            exit 0
        }
        throw
    }
    if ($env:EXPECT_IPC_DENIED -eq '1') { throw 'Unrelated UID unexpectedly connected to IPC' }
    $stream = [System.Net.Sockets.NetworkStream]::new($socket, $false)
    $reader = [System.IO.StreamReader]::new($stream)
    $writer = [System.IO.StreamWriter]::new($stream, [System.Text.UTF8Encoding]::new($false), 1024, $true)
    $writer.AutoFlush = $true
    if ($mcp) {
        # The shell image deliberately has no GitHub binary or credential.
        # Its broker must accept the connection and report the missing server.
        $writer.WriteLine('{"command":"github","arguments":[]}')
        $reply = $reader.ReadLine() | ConvertFrom-Json
        if ($reply.ok -ne $false) { throw 'MCP broker did not report the absent server' }
    } else {
        $writer.WriteLine('{"command":"printf ipc-ok","timeout":5}')
        $reply = $reader.ReadLine() | ConvertFrom-Json
        if ($reply.exitCode -ne 0 -or $reply.stdout -ne 'ipc-ok') { throw 'Shell IPC response was incorrect' }
    }
    Write-Output 'IPC request succeeded'
} finally { $socket.Dispose() }
