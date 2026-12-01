#Requires -Version 7.2
[CmdletBinding()]
param(
    [string] $WorkflowPath = (Join-Path (Split-Path -Parent $PSScriptRoot) '.github/workflows/build-and-deploy.yml')
)

$ErrorActionPreference = 'Stop'

function Get-JobBlock {
    param([string] $Source, [string] $Name)
    $pattern = '(?ms)^  ' + [regex]::Escape($Name) +
        ':[ \t]*\r?\n(?<body>.*?)(?=^  [A-Za-z0-9_-]+:[ \t]*\r?\n|\z)'
    $match = [regex]::Match($Source, $pattern)
    if (!$match.Success) { throw "Workflow job not found: $Name." }
    return $match.Groups['body'].Value
}

function Get-StepBlock {
    param([string] $Job, [string] $Name)
    $pattern = '(?ms)^      - name: ' + [regex]::Escape($Name) +
        '[ \t]*\r?\n(?<body>.*?)(?=^      - (?:name|uses):|\z)'
    $match = [regex]::Match($Job, $pattern)
    if (!$match.Success) { throw "Workflow step not found: $Name." }
    return $match.Groups['body'].Value
}

function Assert-Pattern {
    param([string] $Text, [string] $Pattern, [string] $Message)
    if ($Text -notmatch $Pattern) { throw $Message }
}

function Assert-CanonicalDownload {
    param([string] $Step, [string] $Consumer)
    Assert-Pattern $Step 'uses:[ \t]*actions/download-artifact@' "$Consumer must download an Actions artifact."
    Assert-Pattern $Step 'artifact-ids:[ \t]*\$\{\{[ \t]*needs\.package\.outputs\.artifact-id[ \t]*\}\}' `
        "$Consumer must download the canonical artifact ID."
    Assert-Pattern $Step 'merge-multiple:[ \t]*true' "$Consumer must extract the canonical artifact directly."
    Assert-Pattern $Step 'digest-mismatch:[ \t]*error' "$Consumer must fail on an artifact digest mismatch."
}

function Assert-CanonicalHashInput {
    param([string] $Step, [string] $Consumer)
    Assert-Pattern $Step 'EXPECTED_PACKAGE_SHA256:[ \t]*\$\{\{[ \t]*needs\.package\.outputs\.sha256[ \t]*\}\}' `
        "$Consumer must use the canonical package SHA-256."
}

function Assert-WorkflowContract {
    param([string] $Source)
    $package = Get-JobBlock $Source 'package'
    $build = Get-JobBlock $Source 'build'
    $automerge = Get-JobBlock $Source 'automerge'
    $deploy = Get-JobBlock $Source 'deploy-nuget'

    Assert-Pattern $Source '(?m)^  pull_request:\r?\n    branches: \[ main \][ \t]*$' `
        'The workflow must run its build checks for pull requests to main.'
    foreach ($job in @($package, $build)) {
        $steps = [regex]::Matches($job, '(?ms)^      - (?:name|uses):[^\r\n]*\r?\n.*?(?=^      - (?:name|uses):|\z)')
        if ($steps.Count -eq 0) { throw 'A build or package job has no steps.' }
        foreach ($step in $steps) {
            if ($step.Value -notmatch '(?m)^        timeout-minutes:[ \t]*10[ \t]*$') {
                throw 'Each package and build step must have a 10-minute timeout.'
            }
        }
    }

    $pack = Get-StepBlock $package 'Pack canonical tool'
    Assert-Pattern $pack '(?m)^[ \t]*run:[ \t]*dotnet[ \t]+pack\b[^\r\n]*--output[ \t]+NuGet[ \t]*$' `
        'The package job must pack the canonical tool into NuGet.'
    if ([regex]::Matches($Source, '(?m)^[ \t]*(?:run:[ \t]*)?dotnet[ \t]+pack\b').Count -ne 1) {
        throw 'Only the canonical package job may pack the tool.'
    }

    $metadataTest = Get-StepBlock $package 'Test package metadata'
    Assert-Pattern $metadataTest 'Test-PackageMetadata\.ps1[^\r\n]*-PackageDirectory[ \t]+''NuGet''' `
        'The canonical package must pass its metadata and mutation tests.'
    $pushTest = Get-StepBlock $package 'Test publish outcome reporting offline'
    Assert-Pattern $pushTest 'Test-NuGetPushOutput\.ps1[^\r\n]*-PackageDirectory[ \t]+''NuGet''' `
        'The guarded push outcome must be tested with an offline stub.'
    if ($metadataTest -match '(?m)^[ \t]*if:' -or $pushTest -match '(?m)^[ \t]*if:') {
        throw 'Package metadata and offline push tests must run unconditionally.'
    }

    $fingerprint = Get-StepBlock $package 'Fingerprint canonical package'
    Assert-Pattern $fingerprint '(?m)^[ \t]*id:[ \t]*fingerprint[ \t]*$' 'The package fingerprint step must have an output ID.'
    Assert-Pattern $fingerprint '\$packages\.Count[ \t]*-ne[ \t]*1' 'The package job must fingerprint exactly one package.'
    Assert-Pattern $fingerprint 'Get-FileHash[^\r\n]*-Algorithm[ \t]+SHA256' 'The canonical package must be SHA-256 fingerprinted.'
    Assert-Pattern $package 'sha256:[ \t]*\$\{\{[ \t]*steps\.fingerprint\.outputs\.sha256[ \t]*\}\}' `
        'The producer must expose its package SHA-256.'
    $upload = Get-StepBlock $package 'Upload canonical NuGet artifact'
    Assert-Pattern $upload '(?m)^[ \t]*id:[ \t]*upload[ \t]*$' 'The canonical artifact upload must have an output ID.'
    Assert-Pattern $upload 'uses:[ \t]*actions/upload-artifact@' 'The canonical package must be uploaded as an Actions artifact.'
    Assert-Pattern $upload '(?m)^[ \t]*name:[ \t]*NuGet[ \t]*$' 'The canonical artifact must be named NuGet.'
    Assert-Pattern $upload '(?m)^[ \t]*path:[ \t]*NuGet[ \t]*$' 'The canonical artifact must contain the packed NuGet directory.'
    Assert-Pattern $upload 'if-no-files-found:[ \t]*error' 'Missing canonical packages must fail the upload.'
    Assert-Pattern $package 'artifact-id:[ \t]*\$\{\{[ \t]*steps\.upload\.outputs\.artifact-id[ \t]*\}\}' `
        'The producer must expose its immutable artifact ID.'
    if ($package.IndexOf('      - name: Fingerprint canonical package') -gt
        $package.IndexOf('      - name: Upload canonical NuGet artifact')) {
        throw 'The canonical package must be fingerprinted before it is uploaded.'
    }
    if ($package.IndexOf('      - name: Test package metadata') -gt
        $package.IndexOf('      - name: Fingerprint canonical package') -or
        $package.IndexOf('      - name: Test publish outcome reporting offline') -gt
        $package.IndexOf('      - name: Fingerprint canonical package')) {
        throw 'Package metadata and offline push tests must precede fingerprinting.'
    }

    Assert-Pattern $build '(?m)^    needs:[ \t]*package[ \t]*$' 'The matrix must wait for the canonical package.'
    Assert-Pattern $build '(?m)^    if:[ \t]*\$\{\{[ \t]*always\(\)[ \t]*\}\}[ \t]*$' `
        'The matrix must report failures even if the package job fails.'
    $readiness = Get-StepBlock $build 'Require canonical package'
    Assert-Pattern $readiness 'PACKAGE_RESULT:[ \t]*\$\{\{[ \t]*needs\.package\.result[ \t]*\}\}' `
        'The matrix must check the package job result.'
    Assert-Pattern $readiness '\$env:PACKAGE_RESULT[ \t]*-ne[ \t]*''success''' `
        'The matrix must fail when the package job fails.'
    Assert-Pattern $readiness 'PACKAGE_ARTIFACT_ID:[ \t]*\$\{\{[ \t]*needs\.package\.outputs\.artifact-id[ \t]*\}\}' `
        'The matrix must check the canonical artifact ID.'
    Assert-CanonicalHashInput $readiness 'The matrix readiness check'
    Assert-Pattern $build 'os:[ \t]*\[windows-latest,[ \t]*ubuntu-latest,[ \t]*macos-latest\]' `
        'The matrix must cover Windows, Linux, and macOS.'
    if ($build -match 'github\.actor|dependabot') {
        throw 'The build matrix must run for non-Dependabot pull requests too.'
    }
    $linuxTests = Get-StepBlock $build 'dotnet test with coverage'
    Assert-Pattern $linuxTests "if:[ \t]*runner\.os[ \t]*==[ \t]*'Linux'" 'Linux must run the coverage step.'
    Assert-Pattern $linuxTests 'Invoke-CiTests\.ps1[^\r\n]*-CoverageDirectory[ \t]+\(Join-Path[ \t]+''TestResults''[ \t]+''ci-coverage''\)' `
        'Linux coverage must test the whole solution through the shared test command.'
    if ($linuxTests -match '-TestFilter') {
        throw 'Linux baseline coverage must run the full unfiltered solution suite.'
    }
    $otherTests = Get-StepBlock $build 'dotnet test'
    Assert-Pattern $otherTests 'Invoke-CiTests\.ps1' 'Windows and macOS must use the solution test command.'
    Assert-Pattern $otherTests "if:[ \t]*runner\.os[ \t]*!=[ \t]*'Linux'" `
        'Both Windows and macOS must run the solution tests.'

    $discoveryChecks = Get-StepBlock $build 'Test solution discovery and regressions'
    Assert-Pattern $discoveryChecks 'Invoke-CiDiscoveryChecks\.ps1[^\r\n]*-BaselineCoverageDirectory[ \t]+\(Join-Path[ \t]+''TestResults''[ \t]+''ci-coverage''\)' `
        'The matrix must run the discovery guard and regressions through the shared parallel gate.'
    Assert-Pattern $discoveryChecks "if:[ \t]*runner\.os[ \t]*==[ \t]*'Linux'" `
        'Linux must run both discovery checks.'
    if ($build.IndexOf('      - name: dotnet test with coverage') -gt
        $build.IndexOf('      - name: Test solution discovery and regressions')) {
        throw 'The full solution suite must run before the filtered discovery guards.'
    }

    $automergeCondition = "github.event_name == 'pull_request' && github.actor == 'dependabot[bot]'"
    Assert-Pattern $automerge ([regex]::Escape($automergeCondition)) `
        'Automerge must remain limited to Dependabot pull requests.'
    Assert-Pattern $automerge '(?m)^    needs:[ \t]*build[ \t]*$' `
        'Dependabot automerge must wait for every build-matrix result.'

    $report = Get-StepBlock $build 'ReportGenerator'
    Assert-Pattern $report "if:[ \t]*runner\.os[ \t]*==[ \t]*'Linux'" 'Linux must generate the merged coverage report.'
    Assert-Pattern $report 'reports:[ \t]*\$\{\{[ \t]*steps\.coverage\.outputs\.reports[ \t]*\}\}' `
        'ReportGenerator must merge the discovered coverage reports.'
    Assert-Pattern $report '(?m)^[ \t]*targetdir:[ \t]*coveragereport[ \t]*$' `
        'ReportGenerator must write to the uploaded coverage directory.'
    Assert-Pattern $report '(?m)^[ \t]*reporttypes:[ \t]*Html;MarkdownSummaryGithub[ \t]*$' `
        'ReportGenerator must produce HTML and the PR summary.'
    $inputs = Get-StepBlock $build 'Include coverage inputs'
    Assert-Pattern $inputs "if:[ \t]*runner\.os[ \t]*==[ \t]*'Linux'" `
        'Linux must include the coverage inputs in the artifact and summary.'
    Assert-Pattern $inputs 'Publish-CiCoverageInputs\.ps1[^\r\n]*-CoverageDirectory[ \t]+\(Join-Path[ \t]+''TestResults''[ \t]+''ci-coverage''\)[^\r\n]*-ReportDirectory[ \t]+''coveragereport''' `
        'The coverage artifact and summary must include the reports used by ReportGenerator.'
    $coverageUpload = Get-StepBlock $build 'Upload Code Coverage Report'
    Assert-Pattern $coverageUpload "if:[ \t]*runner\.os[ \t]*==[ \t]*'Linux'" 'Linux must upload the coverage artifact.'
    Assert-Pattern $coverageUpload 'uses:[ \t]*actions/upload-artifact@' 'Coverage must be uploaded as an Actions artifact.'
    Assert-Pattern $coverageUpload '(?m)^[ \t]*name:[ \t]*CodeCoverage[ \t]*$' 'The coverage artifact must be named CodeCoverage.'
    Assert-Pattern $coverageUpload '(?m)^[ \t]*path:[ \t]*coveragereport[ \t]*$' 'The coverage artifact must contain the report and inputs.'
    Assert-Pattern $coverageUpload 'if-no-files-found:[ \t]*error' 'Missing coverage artifacts must fail the upload.'
    if ($build.IndexOf('      - name: ReportGenerator') -gt $build.IndexOf('      - name: Include coverage inputs') -or
        $build.IndexOf('      - name: Include coverage inputs') -gt $build.IndexOf('      - name: Upload Code Coverage Report')) {
        throw 'Coverage inputs must be included after report generation and before artifact upload.'
    }
    $download = Get-StepBlock $build 'Download canonical NuGet artifact'
    Assert-CanonicalDownload $download 'The matrix'
    Assert-Pattern $download '(?m)^[ \t]*path:[ \t]*NuGet[ \t]*$' 'The matrix must extract the canonical artifact into NuGet.'
    $downloadedMetadata = Get-StepBlock $build 'Test downloaded package metadata'
    Assert-CanonicalHashInput $downloadedMetadata 'The matrix metadata test'
    Assert-Pattern $downloadedMetadata 'Test-PackageMetadata\.ps1[^\r\n]*-PackageDirectory[ \t]+''NuGet''[^\r\n]*-ExpectedSha256[ \t]+\$env:EXPECTED_PACKAGE_SHA256' `
        'The matrix must validate downloaded package metadata.'
    $smoke = Get-StepBlock $build 'Test packed tool installation and server'
    Assert-CanonicalHashInput $smoke 'The matrix smoke test'
    Assert-Pattern $smoke 'Test-PackedTool\.ps1[^\r\n]*-PackageDirectory[ \t]+''NuGet''[^\r\n]*-ExpectedSha256[ \t]+\$env:EXPECTED_PACKAGE_SHA256' `
        'The matrix must smoke-test the downloaded NuGet package against its canonical SHA-256.'
    $provenance = Get-StepBlock $build 'Test packed tool provenance guard'
    Assert-Pattern $provenance "if:[ \t]*runner\.os[ \t]*==[ \t]*'Linux'" `
        'Linux must exercise the package provenance guard.'
    Assert-CanonicalHashInput $provenance 'The provenance mutation'
    Assert-Pattern $provenance 'Test-PackedToolProvenance\.ps1[^\r\n]*-ExpectedSha256[ \t]+\$env:EXPECTED_PACKAGE_SHA256' `
        'The matrix must exercise the package provenance guard.'
    $installState = Get-StepBlock $build 'Test install-state recovery'
    Assert-Pattern $installState 'Test-InstallState\.ps1' 'The matrix must retain the install-state test.'
    if ($build.IndexOf('      - name: Download canonical NuGet artifact') -gt
        $build.IndexOf('      - name: Test downloaded package metadata') -or
        $build.IndexOf('      - name: Test downloaded package metadata') -gt
        $build.IndexOf('      - name: Test packed tool installation and server')) {
        throw 'The matrix must download and validate the canonical package before smoke-testing it.'
    }

    Assert-Pattern $deploy '(?m)^    if:[ \t]*\$\{\{[ \t]*github\.event_name[ \t]*==[ \t]*''push''[ \t]*&&[ \t]*github\.ref[ \t]*==[ \t]*''refs/heads/main''[ \t]*\}\}[ \t]*$' `
        'Deployment must run only on pushes to main.'
    Assert-Pattern $deploy '(?m)^    needs:[ \t]*\[package,[ \t]*build\][ \t]*$' `
        'Deployment must depend on both the canonical package and the whole matrix.'
    Assert-Pattern $deploy '(?m)^      id-token:[ \t]*write[ \t]*$' `
        'Trusted Publishing must be able to request an OIDC token.'
    $releaseDownload = Get-StepBlock $deploy 'Download canonical NuGet artifact'
    Assert-CanonicalDownload $releaseDownload 'Deployment'
    if ($releaseDownload -match '(?m)^[ \t]*path:') {
        throw 'Deployment must download the canonical package into the workspace used by dotnet nuget push.'
    }
    $releaseCheck = Get-StepBlock $deploy 'Verify release artifact identity'
    Assert-CanonicalHashInput $releaseCheck 'Deployment'
    Assert-Pattern $releaseCheck 'Get-FileHash[^\r\n]*-Algorithm[ \t]+SHA256' 'Deployment must hash the downloaded package.'
    Assert-Pattern $releaseCheck '\$actual[ \t]*-ne[ \t]*\$env:EXPECTED_PACKAGE_SHA256' `
        'Deployment must reject a package with a different SHA-256.'
    if ($deploy.IndexOf('      - name: Verify release artifact identity') -gt
        $deploy.IndexOf('      - name: NuGet login')) {
        throw 'Deployment must verify the artifact before obtaining publishing credentials.'
    }
    $login = Get-StepBlock $deploy 'NuGet login (OIDC → temporary API key)'
    Assert-Pattern $login 'uses:[ \t]*NuGet/login@' 'Deployment must use NuGet Trusted Publishing.'
    Assert-Pattern $login 'user:[ \t]*\$\{\{[ \t]*secrets\.NUGET_USER[ \t]*\}\}' `
        'Trusted Publishing must use the configured NuGet username.'
    $releasePush = Get-StepBlock $deploy 'Push NuGet (Trusted Publishing)'
    Assert-Pattern $releasePush 'NUGET_PUSH_API_KEY:[ \t]*\$\{\{[ \t]*steps\.login\.outputs\.NUGET_API_KEY[ \t]*\}\}' `
        'Deployment must use the temporary Trusted Publishing API key.'
    Assert-Pattern $releasePush 'dotnet[ \t]+nuget[ \t]+push[ \t]+\$packages\[0\]\.FullName' `
        'Deployment must push the single verified package.'
    Assert-Pattern $releasePush '(?m)^            --source[^\r\n]*--skip-duplicate[^\r\n]*--no-symbols[^\r\n]*--force-english-output[^\r\n]*$' `
        'Deployment must skip duplicates, avoid symbol pushes, and force English output.'
    Assert-Pattern $releasePush 'NUGET_PUBLISH_OUTCOME=published' 'Deployment must report a new package.'
    Assert-Pattern $releasePush 'NUGET_PUBLISH_OUTCOME=duplicate' 'Deployment must report a duplicate package.'
}

function Assert-CoverageCommentContract {
    param([string] $Source)
    Assert-Pattern $Source 'gh[ \t]+run[ \t]+download[^\r\n]*-n[ \t]+CodeCoverage' `
        'The PR comment workflow must download the CodeCoverage artifact.'
    Assert-Pattern $Source '(?m)^[ \t]*path:[ \t]*SummaryGithub\.md[ \t]*$' `
        'The PR comment must use the generated coverage summary.'
}

function Assert-CiDiscoveryRunnerContract {
    $runnerPath = Join-Path $PSScriptRoot 'Invoke-CiDiscoveryChecks.ps1'
    $runner = Get-Content -LiteralPath $runnerPath -Raw
    Assert-Pattern $runner 'Test-CiDiscovery\.ps1' 'The parallel runner must execute the discovery guard.'
    Assert-Pattern $runner 'Test-CiDiscoveryRegression\.ps1' 'The parallel runner must execute both regression scenarios.'
    Assert-Pattern $runner '\$process\.Start\(\)' 'The parallel runner must start each independent check.'
    Assert-Pattern $runner '\$entry\.Process\.WaitForExit\(\)' 'The parallel runner must wait for every check.'
    Assert-Pattern $runner '\$entry\.Process\.ExitCode[ \t]*-ne[ \t]*0' `
        'The parallel runner must fail when either check fails.'
    $discovery = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Test-CiDiscovery.ps1') -Raw
    Assert-Pattern $discovery 'CI_DISCOVERY_SENTINEL_FAIL' `
        'The discovery guard must retain its new-project sentinel failure probe.'
    $unfilteredSentinel = [regex]::Match($discovery,
        '(?ms)\$failureOutput = @\(.*?\n[ \t]*\$failureExit = \$LASTEXITCODE').Value
    if (!$unfilteredSentinel -or $unfilteredSentinel -match '-TestFilter') {
        throw 'The sentinel probe must invoke the default unfiltered solution test path.'
    }
    $regression = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Test-CiDiscoveryRegression.ps1') -Raw
    Assert-Pattern $regression "ValidateSet\('Duplicate', 'Prefix'\)" `
        'The regression runner must retain both original scenarios.'
    Assert-Pattern $regression "Scenario = @\('Duplicate', 'Prefix'\)" `
        'Both original discovery regression scenarios must run by default.'
    Assert-Pattern $regression 'VersionsAreDistinctAndSortByOrdinaryRunNumbers' `
        'The duplicate-project scenario must retain its original integration test.'
    Assert-Pattern $regression 'BuildEntryEqualityRejectsAliasedArtifactWithDifferentId' `
        'Both discovery regressions must retain the proxy integration test.'
    Assert-Pattern $regression 'AddedProjectIsDiscovered' `
        'Each discovery regression must retain the added-project test.'

    $testRoot = Join-Path (Join-Path (Split-Path -Parent $PSScriptRoot) 'TestResults') `
        "ci-discovery-runner-contract-$([Guid]::NewGuid().ToString('N'))"
    $baseline = Join-Path $testRoot 'baseline'
    $null = New-Item -ItemType Directory -Path $baseline -Force
    $powerShell = (Get-Process -Id $PID).Path
    $firstMarker = Join-Path $testRoot 'first.started'
    $secondMarker = Join-Path $testRoot 'second.started'
    $template = @'
param([string] $BaselineCoverageDirectory)
$marker = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{0}'))
$peer = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{1}'))
[IO.File]::WriteAllText($marker, '')
$deadline = [DateTime]::UtcNow.AddSeconds(8)
while (!(Test-Path -LiteralPath $peer) -and [DateTime]::UtcNow -lt $deadline) {{
    Start-Sleep -Milliseconds 25
}}
if (!(Test-Path -LiteralPath $peer)) {{ exit 23 }}
'@
    $firstSource = $template -f
        [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($firstMarker)),
        [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($secondMarker))
    $secondSource = $template -f
        [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($secondMarker)),
        [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($firstMarker))
    $firstScript = Join-Path $testRoot 'first.ps1'
    $secondScript = Join-Path $testRoot 'second.ps1'
    Set-Content -LiteralPath $firstScript -Value $firstSource -Encoding utf8
    Set-Content -LiteralPath $secondScript -Value $secondSource -Encoding utf8

    try {
        $runnerOutput = @(& $powerShell -NoProfile -File $runnerPath `
            -BaselineCoverageDirectory $baseline -DiscoveryScript $firstScript `
            -RegressionScript $secondScript 2>&1)
        if ($LASTEXITCODE -ne 0) {
            $runnerOutput | ForEach-Object { Write-Host $_ }
            throw 'The discovery runner did not execute both checks concurrently.'
        }
        Write-Host 'PASS: the discovery runner executes independent checks concurrently.'

        $failureScript = Join-Path $testRoot 'failure.ps1'
        $successScript = Join-Path $testRoot 'success.ps1'
        Set-Content -LiteralPath $failureScript -Value 'param([string] $BaselineCoverageDirectory); exit 17' -Encoding utf8
        Set-Content -LiteralPath $successScript -Value 'param([string] $BaselineCoverageDirectory); exit 0' -Encoding utf8
        $failureOutput = @(& $powerShell -NoProfile -File $runnerPath `
            -BaselineCoverageDirectory $baseline -DiscoveryScript $failureScript `
            -RegressionScript $successScript 2>&1)
        if ($LASTEXITCODE -eq 0) {
            $failureOutput | ForEach-Object { Write-Host $_ }
            throw 'The discovery runner accepted a failed child check.'
        }
        $global:LASTEXITCODE = 0
        Write-Host 'PASS: the discovery runner propagates child failures.'
    } finally {
        if (Test-Path -LiteralPath $testRoot) {
            Remove-Item -LiteralPath $testRoot -Recurse -Force
        }
    }
}

function Assert-MutationRejected {
    param([string] $Source, [string] $ExpectedMessage)
    $rejected = $false
    try {
        Assert-WorkflowContract $Source
    } catch {
        if ($_.Exception.Message -notlike "*$ExpectedMessage*") { throw }
        $rejected = $true
    }
    if (!$rejected) { throw "Workflow mutation was not rejected: $ExpectedMessage" }
    Write-Host "PASS: workflow mutation rejected: $ExpectedMessage"
}

$source = (Get-Content -LiteralPath $WorkflowPath -Raw).Replace("`r`n", "`n")
Assert-WorkflowContract $source
Write-Host 'PASS: the checked-in workflow uses one canonical package and tests the solution.'
Assert-CiDiscoveryRunnerContract
if ($LASTEXITCODE -ne 0) { throw 'The discovery runner contract left a failed native exit code.' }
$commentPath = Join-Path (Split-Path -Parent $WorkflowPath) 'pr-code-coverage-comment.yml'
$commentSource = (Get-Content -LiteralPath $commentPath -Raw).Replace("`r`n", "`n")
Assert-CoverageCommentContract $commentSource
Write-Host 'PASS: the coverage comment uses the uploaded report summary.'

$timeout = "      - name: Test solution discovery and regressions`n        timeout-minutes: 10"
$mutated = $source.Replace($timeout, "      - name: Test solution discovery and regressions`n        timeout-minutes: 11")
if ($mutated -eq $source) { throw 'Could not mutate the discovery regression timeout.' }
Assert-MutationRejected $mutated 'Each package and build step must have a 10-minute timeout'

$timeout = "      - name: Restore and build package`n        timeout-minutes: 10`n"
$mutated = $source.Replace($timeout, "      - name: Restore and build package`n")
if ($mutated -eq $source) { throw 'Could not remove the package build timeout.' }
Assert-MutationRejected $mutated 'Each package and build step must have a 10-minute timeout'

$readiness = Get-StepBlock (Get-JobBlock $source 'build') 'Require canonical package'
$match = [regex]::Match($readiness, '(?ms)^        run: \|\n(?<commands>.*)\z')
if (!$match.Success) { throw 'The canonical package readiness command was not found.' }
$commands = @($match.Groups['commands'].Value -split "`n" | ForEach-Object {
    if ($_.StartsWith('          ')) { $_.Substring(10) } else { $_ }
}) -join "`n"
$readinessCheck = [scriptblock]::Create($commands)
$originalResult = $env:PACKAGE_RESULT
$originalArtifact = $env:PACKAGE_ARTIFACT_ID
$originalHash = $env:EXPECTED_PACKAGE_SHA256
try {
    $env:PACKAGE_RESULT = 'success'
    $env:PACKAGE_ARTIFACT_ID = '12345'
    $env:EXPECTED_PACKAGE_SHA256 = 'a' * 64
    & $readinessCheck
    foreach ($case in @('failed job', 'missing artifact', 'missing hash')) {
        $env:PACKAGE_RESULT = if ($case -eq 'failed job') { 'failure' } else { 'success' }
        $env:PACKAGE_ARTIFACT_ID = if ($case -eq 'missing artifact') { '' } else { '12345' }
        $env:EXPECTED_PACKAGE_SHA256 = if ($case -eq 'missing hash') { '' } else { 'a' * 64 }
        $rejected = $false
        try {
            & $readinessCheck
        } catch {
            if ($_.Exception.Message -notlike '*did not produce a valid artifact ID and SHA-256*') { throw }
            $rejected = $true
        }
        if (!$rejected) { throw "The matrix readiness check accepted a $case." }
        Write-Host "PASS: the matrix readiness check rejected a $case."
    }
} finally {
    $env:PACKAGE_RESULT = $originalResult
    $env:PACKAGE_ARTIFACT_ID = $originalArtifact
    $env:EXPECTED_PACKAGE_SHA256 = $originalHash
}

$matrixGuard = 'if: ${{ always() }}'
$mutated = $source.Replace($matrixGuard, 'if: ${{ success() }}')
if ($mutated -eq $source) { throw 'Could not mutate the matrix failure guard.' }
Assert-MutationRejected $mutated 'The matrix must report failures even if the package job fails'

$coverageCommand = "& (Join-Path 'scripts' 'Invoke-CiTests.ps1') -CoverageDirectory"
$fixedListCommand = "& (Join-Path 'scripts' 'FixedProjectList.ps1') -CoverageDirectory"
$mutated = $source.Replace($coverageCommand, $fixedListCommand)
if ($mutated -eq $source) { throw 'Could not mutate the Linux coverage command.' }
Assert-MutationRejected $mutated 'Linux coverage must test the whole solution'

$coverageBaseline = "$coverageCommand (Join-Path 'TestResults' 'ci-coverage')"
$mutated = $source.Replace($coverageBaseline, "$coverageBaseline -TestFilter '/*/*/*/OneTestPerModule'")
if ($mutated -eq $source) { throw 'Could not filter the Linux baseline suite.' }
Assert-MutationRejected $mutated 'Linux baseline coverage must run the full unfiltered solution suite'

$otherPlatforms = "if: runner.os != 'Linux'"
$mutated = $source.Replace($otherPlatforms, "if: runner.os == 'Windows'")
if ($mutated -eq $source) { throw 'Could not mutate the Windows/macOS test condition.' }
Assert-MutationRejected $mutated 'Both Windows and macOS must run the solution tests'

$discoveryRunner = 'Invoke-CiDiscoveryChecks.ps1'
$mutated = $source.Replace($discoveryRunner, 'Skip-CiDiscoveryChecks.ps1')
if ($mutated -eq $source) { throw 'Could not mutate the discovery check runner.' }
Assert-MutationRejected $mutated 'The matrix must run the discovery guard and regressions through the shared parallel gate'

$automergeRule = 'if: ${{ github.event_name == ''pull_request'' && github.actor == ''dependabot[bot]'' }}'
$mutated = $source.Replace($automergeRule, 'if: ${{ always() }}')
if ($mutated -eq $source) { throw 'Could not widen the Dependabot automerge condition.' }
Assert-MutationRejected $mutated 'Automerge must remain limited to Dependabot pull requests'

$automergeGate = '  automerge:' + "`n" +
    '    if: ${{ github.event_name == ''pull_request'' && github.actor == ''dependabot[bot]'' }}' + "`n" +
    '    needs: build'
$mutated = $source.Replace($automergeGate, $automergeGate.Replace('needs: build', 'needs: package'))
if ($mutated -eq $source) { throw 'Could not bypass the build matrix for Dependabot automerge.' }
Assert-MutationRejected $mutated 'Dependabot automerge must wait for every build-matrix result'

$reportBinding = 'reports: ${{ steps.coverage.outputs.reports }}'
$mutated = $source.Replace($reportBinding, 'reports: incomplete.xml')
if ($mutated -eq $source) { throw 'Could not mutate the coverage report binding.' }
Assert-MutationRejected $mutated 'ReportGenerator must merge the discovered coverage reports'

$inputScript = 'Publish-CiCoverageInputs.ps1'
$mutated = $source.Replace($inputScript, 'Skip-CiCoverageInputs.ps1')
if ($mutated -eq $source) { throw 'Could not mutate the coverage input publication.' }
Assert-MutationRejected $mutated 'The coverage artifact and summary must include the reports'

$mutatedComment = $commentSource.Replace('path: SummaryGithub.md', 'path: OtherSummary.md')
if ($mutatedComment -eq $commentSource) { throw 'Could not mutate the coverage comment path.' }
$rejected = $false
try {
    Assert-CoverageCommentContract $mutatedComment
} catch {
    if ($_.Exception.Message -notlike '*PR comment must use the generated coverage summary*') { throw }
    $rejected = $true
}
if (!$rejected) { throw 'A coverage comment using the wrong summary was accepted.' }
Write-Host 'PASS: coverage comment mutation rejected: wrong summary path.'

$artifactBinding = 'artifact-ids: ${{ needs.package.outputs.artifact-id }}'
$index = $source.IndexOf($artifactBinding, [StringComparison]::Ordinal)
if ($index -lt 0) { throw 'Could not mutate the matrix artifact binding.' }
$mutated = $source.Remove($index, $artifactBinding.Length).Insert($index, 'artifact-ids: 12345')
Assert-MutationRejected $mutated 'The matrix must download the canonical artifact ID'

$index = $source.LastIndexOf($artifactBinding, [StringComparison]::Ordinal)
if ($index -lt 0) { throw 'Could not mutate the deployment artifact binding.' }
$mutated = $source.Remove($index, $artifactBinding.Length).Insert($index, 'artifact-ids: 12345')
Assert-MutationRejected $mutated 'Deployment must download the canonical artifact ID'

$hashBinding = 'EXPECTED_PACKAGE_SHA256: ${{ needs.package.outputs.sha256 }}'
$smokeIndex = $source.IndexOf('      - name: Test packed tool installation and server', [StringComparison]::Ordinal)
$index = if ($smokeIndex -ge 0) { $source.IndexOf($hashBinding, $smokeIndex, [StringComparison]::Ordinal) } else { -1 }
if ($index -lt 0) { throw 'Could not mutate the matrix package hash binding.' }
$mutated = $source.Remove($index, $hashBinding.Length).Insert($index, 'EXPECTED_PACKAGE_SHA256: independently-computed')
Assert-MutationRejected $mutated 'The matrix smoke test must use the canonical package SHA-256'

$metadataStep = $source.IndexOf('      - name: Test downloaded package metadata', [StringComparison]::Ordinal)
$metadataCommand = 'Test-PackageMetadata.ps1'
$index = if ($metadataStep -ge 0) { $source.IndexOf($metadataCommand, $metadataStep, [StringComparison]::Ordinal) } else { -1 }
if ($index -lt 0) { throw 'Could not mutate the downloaded package metadata check.' }
$mutated = $source.Remove($index, $metadataCommand.Length).Insert($index, 'DisabledMetadataCheck.ps1')
Assert-MutationRejected $mutated 'The matrix must validate downloaded package metadata'

$packCommand = 'run: dotnet pack Keboo.127Cache --configuration Release --no-build --output NuGet'
$mutated = $source.Replace($packCommand, 'run: dotnet --info')
$index = $mutated.IndexOf('      - name: Download canonical NuGet artifact', [StringComparison]::Ordinal)
if ($mutated -eq $source -or $index -lt 0) { throw 'Could not mutate the package producer.' }
$mutated = $mutated.Insert($index, "      - name: Independently pack tool`n        timeout-minutes: 10`n        $packCommand`n`n")
Assert-MutationRejected $mutated 'The package job must pack the canonical tool'

$guard = "if: `${{ github.event_name == 'push' && github.ref == 'refs/heads/main' }}"
foreach ($unsafeGuard in @(
    'if: ${{ true }}',
    "if: `${{ github.event_name == 'push' }}",
    "if: `${{ github.ref == 'refs/heads/main' }}"
)) {
    $mutated = $source.Replace($guard, $unsafeGuard)
    if ($mutated -eq $source) { throw 'Could not mutate the deployment guard.' }
    Assert-MutationRejected $mutated 'Deployment must run only on pushes to main'
}

$loginUser = 'user: ${{ secrets.NUGET_USER }}'
$mutated = $source.Replace($loginUser, 'user: incorrect-user')
if ($mutated -eq $source) { throw 'Could not mutate the Trusted Publishing username.' }
Assert-MutationRejected $mutated 'Trusted Publishing must use the configured NuGet username'

$oidcPermission = 'id-token: write'
$mutated = $source.Replace($oidcPermission, 'id-token: none')
if ($mutated -eq $source) { throw 'Could not mutate the Trusted Publishing permission.' }
Assert-MutationRejected $mutated 'Trusted Publishing must be able to request an OIDC token'

$pushOptions = '--skip-duplicate --no-symbols --force-english-output'
$mutated = $source.Replace($pushOptions, '--no-symbols --force-english-output')
if ($mutated -eq $source) { throw 'Could not mutate the duplicate-skip option.' }
Assert-MutationRejected $mutated 'Deployment must skip duplicates'
