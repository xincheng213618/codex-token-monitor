# Antigravity Stop hook. Publish a completion marker for CodexTokenMonitor.
# https://antigravity.google/docs/hooks/#stop
$ErrorActionPreference = 'Stop'

function Read-TraceSection([IO.FileStream] $stream, [long] $offset, [int] $length) {
    $buffer = [byte[]]::new($length)
    $stream.Position = $offset
    $count = 0
    while ($count -lt $length) {
        $read = $stream.Read($buffer, $count, $length - $count)
        if ($read -eq 0) { break }
        $count += $read
    }
    return [Text.Encoding]::UTF8.GetString($buffer, 0, $count).TrimStart([char]0xFEFF)
}

function Read-TraceTimestamp($value) {
    if ($value -is [DateTimeOffset]) { return $value.ToUniversalTime() }
    if ($value -is [DateTime]) { return [DateTimeOffset]$value.ToUniversalTime() }
    $parsed = [DateTimeOffset]::MinValue
    if ([DateTimeOffset]::TryParse([string]$value, [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$parsed)) {
        return $parsed.ToUniversalTime()
    }
}

try {
    if ($env:CODEX_TOKEN_MONITOR_GEMINI_QUOTA -ceq '1') { return }

    [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
    $stop = [Console]::In.ReadToEnd() | ConvertFrom-Json
    if ($stop.hookEventName -cne 'Stop' -or $stop.fullyIdle -isnot [bool] -or -not $stop.fullyIdle -or
        $stop.terminationReason -cne 'NO_TOOL_CALL' -or
        ($stop.executionNum -isnot [int] -and $stop.executionNum -isnot [long]) -or $stop.executionNum -ne 0 -or
        $stop.continuationActive -isnot [bool] -or $stop.continuationActive -or $stop.error) { return }
    if ($stop.lastUserInput -match '^\s*/(?:usage|quota)(?:\s|$)') { return }

    $conversation = [Guid]::Empty
    if (-not [Guid]::TryParseExact($stop.conversationId, 'D', [ref]$conversation) -or
        $conversation -eq [Guid]::Empty -or -not $stop.transcriptPath) { return }

    $profileDirectory = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
    $transcript = [string]$stop.transcriptPath
    if ($transcript -match '^~[/\\]') { $transcript = Join-Path $profileDirectory $transcript.Substring(2) }
    if (-not [IO.Path]::IsPathRooted($transcript)) { return }
    $transcript = [IO.Path]::GetFullPath($transcript)

    $brainDirectories = @(
        (Join-Path $profileDirectory '.gemini\antigravity\brain'),
        (Join-Path $profileDirectory '.gemini\antigravity-cli\brain'),
        (Join-Path $profileDirectory '.gemini\antigravity-ide\brain')
    )
    if ($env:ANTIGRAVITY_HOME) { $brainDirectories += Join-Path $env:ANTIGRAVITY_HOME 'brain' }
    $transcriptRelative = Join-Path $conversation.ToString('D') '.system_generated\logs\transcript.jsonl'
    $expected = $brainDirectories | ForEach-Object { [IO.Path]::GetFullPath((Join-Path $_ $transcriptRelative)) }
    if ($transcript -notin $expected -or -not [IO.File]::Exists($transcript)) { return }

    $now = [DateTimeOffset]::UtcNow
    $writeTime = [IO.File]::GetLastWriteTimeUtc($transcript)
    if ($writeTime -lt $now.UtcDateTime.AddMinutes(-2) -or $writeTime -gt $now.UtcDateTime.AddSeconds(5)) { return }

    $stream = [IO.File]::Open($transcript, [IO.FileMode]::Open, [IO.FileAccess]::Read,
        ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    try {
        $fileLength = $stream.Length
        $tailLength = [int][Math]::Min($fileLength, 1MB)
        $tailOffset = $fileLength - $tailLength
        $tail = Read-TraceSection $stream $tailOffset $tailLength
        $head = if ($tailOffset -eq 0) { $tail } else {
            Read-TraceSection $stream 0 ([int][Math]::Min($fileLength, 64KB))
        }
    } finally { $stream.Dispose() }

    # A delegated trajectory begins with a system message or a non-explicit user step.
    $first = (($head -split '\r?\n', 2)[0]) | ConvertFrom-Json
    if ($first.step_index -ne 0 -or $first.type -cne 'USER_INPUT' -or $first.source -cne 'USER_EXPLICIT') { return }

    $user = $null
    $final = $null
    $lines = $tail -split '\r?\n'
    $firstWholeLine = if ($tailOffset -eq 0) { 0 } else { 1 }
    for ($index = $lines.Length - 1; $index -ge $firstWholeLine; $index--) {
        $line = $lines[$index]
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if ($null -ne $final -and -not $line.Contains('"USER_INPUT"')) { continue }
        $step = $line | ConvertFrom-Json
        if ($null -eq $final) { $final = $step }
        if ($step.type -ceq 'USER_INPUT') { $user = $step; break }
    }

    # Associate a finished model response with the latest explicit request only.
    if ($null -eq $user -or $user.source -cne 'USER_EXPLICIT' -or $user.status -cne 'DONE' -or
        $null -eq $user.step_index -or $user.step_index -lt 0 -or
        $final.type -cne 'PLANNER_RESPONSE' -or $final.source -cne 'MODEL' -or $final.status -cne 'DONE' -or
        $final.step_index -le $user.step_index -or $final.tool_calls.Count -gt 0) { return }
    $model = if ($final.model) { $final.model } else { $stop.modelName }
    if ($model -isnot [string] -or $model -notmatch '^gemini-[\w.-]+$') { return }

    $submitted = [string]$user.content
    if ($submitted -cmatch '(?s)\A\s*<USER_REQUEST>(.*?)</USER_REQUEST>') { $submitted = $Matches[1] }
    if ($submitted -match '^\s*/(?:usage|quota)(?:\s|$)') { return }
    if ($stop.lastUserInput -is [string] -and $stop.lastUserInput.Trim() -cne '' -and
        ($stop.lastUserInput.Trim() -replace '\r\n', "`n") -cne ($submitted.Trim() -replace '\r\n', "`n")) { return }

    $started = Read-TraceTimestamp $user.created_at
    $lastInvocation = Read-TraceTimestamp $final.created_at
    if ($null -eq $started -or $null -eq $lastInvocation -or
        $lastInvocation -lt $started -or $lastInvocation -gt $now.AddSeconds(5)) { return }

    $turnId = '{0:N}-{1}-{2}' -f $conversation, [long]$user.step_index, $started.UtcTicks
    if (-not $env:LOCALAPPDATA) { return }
    $events = Join-Path $env:LOCALAPPDATA 'GeminiTokenMonitor\quota-stop-events'
    [void][IO.Directory]::CreateDirectory($events)
    $pending = Join-Path $events ($turnId + '.json')
    $done = Join-Path $events ($turnId + '.done')
    if ([IO.File]::Exists($pending) -or [IO.File]::Exists($done)) { return }

    $temp = Join-Path $events ([Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        $json = @{ TurnId = $turnId; OccurredUtc = $now.ToString('O'); StartedUtc = $started.ToString('O') } |
            ConvertTo-Json -Compress
        [IO.File]::WriteAllText($temp, $json, [Text.UTF8Encoding]::new($false))
        if (-not [IO.File]::Exists($done)) { [IO.File]::Move($temp, $pending) }
    } finally { [IO.File]::Delete($temp) }
} catch {
    # A missing, still-changing, or unsupported transcript must not interrupt the session.
} finally {
    [Console]::Out.WriteLine('{"decision":"stop"}')
}
