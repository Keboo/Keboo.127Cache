#Requires -Version 7.2
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Join-Path (Split-Path -Parent $PSScriptRoot) (Join-Path 'TestResults' "ci-output-$([Guid]::NewGuid().ToString('N'))")
$null = New-Item -ItemType Directory -Path $root
$pwsh = (Get-Process -Id $PID).Path
$helper = Join-Path $PSScriptRoot 'Write-CiCapturedOutput.ps1'

function Test-LiveCapture {
    param([string] $HelperPath, [bool] $ExpectedLive, [string] $Name)

    $signal = Join-Path $root "$Name.signal"
    $result = Join-Path $root "$Name.json"
    $start = [Diagnostics.ProcessStartInfo]::new($pwsh)
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @(
            '-NoProfile', '-File', (Join-Path $root 'capture.ps1'),
            '-Helper', $HelperPath, '-Producer', (Join-Path $root 'producer.ps1'),
            '-Signal', $signal, '-Result', $result
        )) { $start.ArgumentList.Add($argument) }

    $process = [Diagnostics.Process]::Start($start)
    $errors = $process.StandardError.ReadToEndAsync()
    $seen = [Collections.Generic.List[string]]::new()
    try {
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        $pending = $process.StandardOutput.ReadLineAsync()
        while ($seen.Count -lt 2 -and $deadline.Elapsed.TotalSeconds -lt 5) {
            if ($pending.IsCompleted) {
                $line = $pending.GetAwaiter().GetResult()
                if ($null -eq $line) { break }
                if ($line -in @('stdout-marker', 'stderr-marker')) { $seen.Add($line) }
                $pending = $process.StandardOutput.ReadLineAsync()
            }
            Start-Sleep -Milliseconds 20
        }
        $live = $seen.Contains('stdout-marker') -and $seen.Contains('stderr-marker')
        if ($live -ne $ExpectedLive -or $process.HasExited) {
            throw "$Name did not preserve the expected live output while the producer was waiting."
        }
        Set-Content -LiteralPath $signal -Value 'release'
        if (!$process.WaitForExit(5000)) { throw "$Name did not finish after releasing the producer." }
        $errorText = $errors.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 7) { throw "$Name lost the native failure exit code: $($process.ExitCode). $errorText" }
        $capture = Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
        if ($capture.ExitCode -ne 7 -or $capture.Lines.Count -ne 2 -or
            @($capture.Lines | Where-Object { $_ -ceq 'stdout-marker' }).Count -ne 1 -or
            @($capture.Lines | Where-Object { $_ -ceq 'stderr-marker' }).Count -ne 1) {
            throw "$Name changed the captured stdout/stderr evidence: $(Get-Content -LiteralPath $result -Raw)"
        }
    } finally {
        if (!$process.HasExited) {
            $process.Kill($true)
            $null = $process.WaitForExit(5000)
        }
        $process.Dispose()
    }
}

try {
    Set-Content -LiteralPath (Join-Path $root 'producer.ps1') -Value @'
param([string] $Signal)
[Console]::Out.WriteLine('stdout-marker')
[Console]::Error.WriteLine('stderr-marker')
$deadline = [Diagnostics.Stopwatch]::StartNew()
while (!(Test-Path -LiteralPath $Signal)) {
    if ($deadline.Elapsed.TotalSeconds -gt 15) { exit 99 }
    Start-Sleep -Milliseconds 20
}
exit 7
'@
    Set-Content -LiteralPath (Join-Path $root 'capture.ps1') -Value @'
param([string] $Helper, [string] $Producer, [string] $Signal, [string] $Result)
$pwsh = (Get-Process -Id $PID).Path
$lines = @(& $pwsh -NoProfile -File $Producer -Signal $Signal 2>&1 | & $Helper)
$code = $LASTEXITCODE
@{ ExitCode = $code; Lines = @($lines | ForEach-Object { $_.ToString() }) } |
    ConvertTo-Json | Set-Content -LiteralPath $Result
exit $code
'@
    Test-LiveCapture -HelperPath $helper -ExpectedLive $true -Name 'streamed'
    Write-Host 'PASS: stdout and stderr are visible before child exit, captured once, and retain exit code 7.'

    $source = Get-Content -LiteralPath $helper -Raw
    $mutation = $source.Replace('Write-Host $InputObject', '$null = $InputObject')
    if ($mutation -ceq $source) { throw 'Could not mutate the actual live-output helper.' }
    $mutatedHelper = Join-Path $root 'buffered.ps1'
    Set-Content -LiteralPath $mutatedHelper -Value $mutation
    Test-LiveCapture -HelperPath $mutatedHelper -ExpectedLive $false -Name 'buffered'
    Write-Host 'PASS: removing live forwarding reproduces missing pre-exit evidence without changing captured results.'
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
