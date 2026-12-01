#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $BaselineCoverageDirectory,
    [string] $DiscoveryScript = (Join-Path $PSScriptRoot 'Test-CiDiscovery.ps1'),
    [string] $RegressionScript = (Join-Path $PSScriptRoot 'Test-CiDiscoveryRegression.ps1')
)

$ErrorActionPreference = 'Stop'
$baseline = (Resolve-Path -LiteralPath $BaselineCoverageDirectory).Path
$powerShell = (Get-Process -Id $PID).Path
$checks = @(
    [pscustomobject]@{
        Name = 'Discovery guard'
        Script = (Resolve-Path -LiteralPath $DiscoveryScript).Path
    }
    [pscustomobject]@{
        Name = 'Discovery regressions'
        Script = (Resolve-Path -LiteralPath $RegressionScript).Path
    }
)
$processes = @()

try {
    foreach ($check in $checks) {
        $startInfo = [Diagnostics.ProcessStartInfo]::new($powerShell)
        $startInfo.UseShellExecute = $false
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        foreach ($argument in @(
                '-NoProfile',
                '-File',
                $check.Script,
                '-BaselineCoverageDirectory',
                $baseline
            )) {
            $startInfo.ArgumentList.Add($argument)
        }

        $process = [Diagnostics.Process]::new()
        $process.StartInfo = $startInfo
        if (!$process.Start()) { throw "Could not start $($check.Name)." }
        $processes += [pscustomobject]@{
            Name = $check.Name
            Process = $process
            StandardOutput = $process.StandardOutput.ReadToEndAsync()
            StandardError = $process.StandardError.ReadToEndAsync()
        }
    }

    foreach ($entry in $processes) {
        $entry.Process.WaitForExit()
    }

    $failures = @()
    foreach ($entry in $processes) {
        Write-Host "=== $($entry.Name) ==="
        $stdout = $entry.StandardOutput.GetAwaiter().GetResult()
        $stderr = $entry.StandardError.GetAwaiter().GetResult()
        if ($stdout) { Write-Host ($stdout.TrimEnd()) }
        if ($stderr) { Write-Host ($stderr.TrimEnd()) }
        if ($entry.Process.ExitCode -ne 0) {
            $failures += "$($entry.Name) exited with code $($entry.Process.ExitCode)."
        }
    }

    if ($failures.Count -gt 0) {
        throw ($failures -join ' ')
    }

    Write-Host 'PASS: discovery guard and both discovery regressions completed successfully.'
}
catch {
    foreach ($entry in $processes) {
        if (!$entry.Process.HasExited) {
            $entry.Process.Kill($true)
            $entry.Process.WaitForExit()
        }
    }
    throw
}
finally {
    foreach ($entry in $processes) {
        $entry.Process.Dispose()
    }
}
