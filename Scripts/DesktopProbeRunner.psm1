#Requires -Version 7.0
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:RepositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))

function Assert-ProbeCondition([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Invoke-DesktopChildProcess {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [Parameter(Mandatory)][string]$LogPrefix,
        [Parameter(Mandatory)][int]$TimeoutSeconds
    )
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $FilePath
    $info.WorkingDirectory = $WorkingDirectory
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $info.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $started = $false
    try {
        if (-not $process.Start()) { throw "Could not start $FilePath" }
        $started = $true
        $childId = $process.Id
        # Drain both pipes concurrently; a verbose build must not block on stderr.
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $timedOut = -not $process.WaitForExit($TimeoutSeconds * 1000)
        if ($timedOut) {
            # This handle belongs to the child we just created, never a user app.
            if (-not $process.HasExited) {
                try { $process.Kill($true) }
                catch [InvalidOperationException] { if (-not $process.HasExited) { throw } }
            }
            if (-not $process.WaitForExit(10000)) { throw "Child $childId did not exit after timeout termination." }
        }
        if (-not $stdout.Wait(5000) -or -not $stderr.Wait(5000)) { throw "Child $childId did not close its output pipes." }
        [IO.File]::WriteAllText("$LogPrefix.stdout.log", $stdout.GetAwaiter().GetResult())
        [IO.File]::WriteAllText("$LogPrefix.stderr.log", $stderr.GetAwaiter().GetResult())
        return [pscustomobject]@{
            ProcessId = $childId
            ExitCode = $process.ExitCode
            TimedOut = $timedOut
            ElapsedMilliseconds = $watch.ElapsedMilliseconds
            Stdout = "$LogPrefix.stdout.log"
            Stderr = "$LogPrefix.stderr.log"
        }
    }
    finally {
        if ($started -and -not $process.HasExited) {
            try { $process.Kill($true); [void]$process.WaitForExit(10000) }
            catch [InvalidOperationException] { if (-not $process.HasExited) { throw } }
        }
        $process.Dispose()
    }
}

function Get-ProbeCheck($Report, [string]$Name) {
    $matches = @($Report.checks | Where-Object check -EQ $Name)
    Assert-ProbeCondition ($matches.Count -eq 1) "Expected exactly one '$Name' check."
    return $matches[0]
}

function Assert-ProbeFlags($Check, [hashtable]$Flags) {
    foreach ($name in $Flags.Keys) {
        $value = $Check.$name
        Assert-ProbeCondition ($value -is [bool] -and $value -eq $Flags[$name]) "Check '$($Check.check)' has invalid '$name'."
    }
}

function Test-DesktopProbeReport {
    param(
        [Parameter(Mandatory)][string]$OutputDirectory,
        [Parameter(Mandatory)][string]$Suite,
        [Parameter(Mandatory)][int]$ProcessId,
        [Parameter(Mandatory)][string]$CoreHash,
        [Parameter(Mandatory)][string]$WpfHash
    )
    $reportPath = Join-Path $OutputDirectory 'ui-probe-results.json'
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    Assert-ProbeCondition ($report.schemaVersion -eq 1 -and $report.suite -ceq $Suite) 'Wrong report schema or suite.'
    Assert-ProbeCondition ($report.processId -eq $ProcessId) 'Report came from a different process.'
    Assert-ProbeCondition ($report.passed -is [bool] -and $report.passed -and [string]::IsNullOrEmpty($report.error)) 'Probe report did not pass.'
    Assert-ProbeCondition ($report.coreSha256 -ceq $CoreHash -and $report.wpfSha256 -ceq $WpfHash) 'Probe did not load the expected production binaries.'
    Assert-ProbeCondition ($report.checks -is [array] -and $report.checks.Count -gt 0) 'Probe report contains no checks.'

    switch ($Suite) {
        'main' {
            $isolation = Get-ProbeCheck $report 'isolation'
            Assert-ProbeFlags $isolation @{ mainLoaded = $false; sharingServerStarted = $false; allClosed = $true; sourceLogsReadOnly = $true }
            Assert-ProbeCondition ($isolation.windowsCreated -eq $isolation.closedWindows) 'Main-window shutdown was incomplete.'
        }
        'settings' {
            $isolation = Get-ProbeCheck $report 'isolation-and-shutdown'
            Assert-ProbeFlags $isolation @{ allClosed = $true; runtimeDrained = $true; mainWindowCreated = $false; sharedNetworkStarted = $false }
        }
        'speed' {
            $isolation = Get-ProbeCheck $report 'isolation'
            Assert-ProbeFlags $isolation @{ allClosed = $true; realLogsRead = $false }
        }
        'analysis' {
            $isolation = Get-ProbeCheck $report 'isolation-and-exit'
            Assert-ProbeFlags $isolation @{ mainWindowConstructed = $false; sharingServerStarted = $false; allClosed = $true }
        }
    }

    if ($Suite -in @('main', 'settings', 'analysis')) {
        Assert-ProbeCondition ($isolation.appServerCommands -eq 0) "Account CLI discovery was enabled for the $Suite probe."
    }
    $prefix = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $isolationPath = [IO.Path]::GetFullPath($isolation.isolatedRoot)
    Assert-ProbeCondition ($isolationPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) 'Fixture root escaped the suite directory.'
    $renderCount = @($report.checks | Where-Object check -EQ 'render').Count
    return [pscustomobject]@{ ReportPath = $reportPath; BehaviorChecks = $report.checks.Count - $renderCount; Renders = $renderCount }
}

function Invoke-DesktopRegression {
    [CmdletBinding()]
    param(
        [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release',
        [ValidateSet('main', 'settings', 'analysis', 'speed')][string[]]$Suite = @('main', 'settings', 'analysis', 'speed'),
        [string]$OutputRoot = 'artifacts\desktop-probes',
        [switch]$NoBuild,
        [ValidateRange(1, 1800)][int]$TimeoutSeconds = 120,
        [ValidateRange(1, 1800)][int]$BuildTimeoutSeconds = 300
    )
    Assert-ProbeCondition $IsWindows 'Desktop probes require Windows and PowerShell 7.'
    Assert-ProbeCondition ($Suite.Count -gt 0) 'At least one suite is required.'
    # PowerShell's ValidateSet accepts different casing; the probe CLI and
    # report contract deliberately use canonical names.
    $Suite = @($Suite | ForEach-Object { $_.ToLowerInvariant() })
    $Configuration = if ($Configuration -ieq 'Release') { 'Release' } else { 'Debug' }
    $root = [IO.Path]::GetFullPath($OutputRoot, $script:RepositoryRoot)
    $runRoot = Join-Path $root ((Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($runRoot) | Out-Null
    $summaryPath = Join-Path $runRoot 'desktop-regression.json'
    $summary = [ordered]@{ schemaVersion = 1; passed = $false; configuration = $Configuration; noBuild = [bool]$NoBuild; startedAtUtc = [DateTimeOffset]::UtcNow.ToString('O'); build = $null; suites = @(); error = $null }
    try {
        $dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
        if (-not $NoBuild) {
            Write-Host '[build] Building solution and desktop probes...'
            $summary.build = Invoke-DesktopChildProcess -FilePath $dotnet -Arguments @('build', (Join-Path $script:RepositoryRoot 'CodexTokenMonitor.slnx'), '-c', $Configuration) -WorkingDirectory $script:RepositoryRoot -LogPrefix (Join-Path $runRoot 'build') -TimeoutSeconds $BuildTimeoutSeconds
            Assert-ProbeCondition (-not $summary.build.TimedOut -and $summary.build.ExitCode -eq 0) "Build failed; see logs in $runRoot"
        }
        $target = "bin\$Configuration\net10.0-windows10.0.19041.0"
        if ($Configuration -eq 'Release') { $target = Join-Path $target 'win-x64' }
        $probeDirectory = Join-Path $script:RepositoryRoot "tests\CodexTokenMonitor.Wpf.Probes\$target"
        $probeDll = Join-Path $probeDirectory 'CodexTokenMonitor.Wpf.Probes.dll'
        $wpfDirectory = Join-Path $script:RepositoryRoot "src\CodexTokenMonitor.Wpf\$target"
        Assert-ProbeCondition (Test-Path -LiteralPath $probeDll -PathType Leaf) 'Probe binary is missing. Run again without -NoBuild.'
        $coreHash = (Get-FileHash -LiteralPath (Join-Path $script:RepositoryRoot "src\CodexTokenMonitor.Core\bin\$Configuration\net10.0\CodexTokenMonitor.Core.dll") -Algorithm SHA256).Hash
        $wpfHash = (Get-FileHash -LiteralPath (Join-Path $wpfDirectory 'CodexTokenMonitor.dll') -Algorithm SHA256).Hash
        Assert-ProbeCondition ((Get-FileHash -LiteralPath (Join-Path $probeDirectory 'CodexTokenMonitor.Core.dll')).Hash -ceq $coreHash -and (Get-FileHash -LiteralPath (Join-Path $probeDirectory 'CodexTokenMonitor.dll')).Hash -ceq $wpfHash) 'Probe copies differ from production binaries. Run again without -NoBuild.'
        $summary['coreSha256'] = $coreHash
        $summary['wpfSha256'] = $wpfHash
        foreach ($name in @($Suite | Select-Object -Unique)) {
            $suiteRoot = Join-Path $runRoot $name
            $item = [ordered]@{ suite = $name; passed = $false; process = $null; validation = $null; error = $null }
            Write-Host "[$name] Running isolated WPF regression..."
            try {
                $item.process = Invoke-DesktopChildProcess -FilePath $dotnet -Arguments @($probeDll, '--suite', $name, '--output', $suiteRoot) -WorkingDirectory $script:RepositoryRoot -LogPrefix (Join-Path $runRoot $name) -TimeoutSeconds $TimeoutSeconds
                Assert-ProbeCondition (-not $item.process.TimedOut) "Suite '$name' timed out after $TimeoutSeconds seconds."
                Assert-ProbeCondition ($item.process.ExitCode -eq 0) "Suite '$name' exited with code $($item.process.ExitCode)."
                $item.validation = Test-DesktopProbeReport -OutputDirectory $suiteRoot -Suite $name -ProcessId $item.process.ProcessId -CoreHash $coreHash -WpfHash $wpfHash
                $item.passed = $true
                Write-Host "[$name] Passed: $($item.validation.BehaviorChecks) behavior checks, $($item.validation.Renders) renders."
            }
            catch { $item.error = $_.Exception.Message; Write-Host "[$name] Failed: $($item.error)" }
            $summary.suites += [pscustomobject]$item
            $summary | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $summaryPath -Encoding utf8
        }
        $summary.passed = @($summary.suites | Where-Object { -not $_.passed }).Count -eq 0
    }
    catch { $summary.error = $_.Exception.Message; Write-Host "Desktop regression failed: $($summary.error)" }
    finally {
        $summary['finishedAtUtc'] = [DateTimeOffset]::UtcNow.ToString('O')
        $summary | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $summaryPath -Encoding utf8
    }
    return [pscustomobject]@{ Passed = $summary.passed; ReportPath = $summaryPath }
}

Export-ModuleMember -Function Invoke-DesktopRegression, Invoke-DesktopChildProcess, Test-DesktopProbeReport
