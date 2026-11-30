param(
    [int] $TimeoutSeconds = 3600,
    [string] $ReportPath = '.\data\real-telegram-acceptance-report.json',
    [string] $CheckoutRoot,
    [string] $ConfigurationEnvPath,
    [string] $DataRootName = 'data',
    [ValidateSet('baseline', 'current')]
    [string] $FlowLabel = 'current',
    [ValidateSet('evidence-v2', 'legacy-sqlite')]
    [string] $EvidenceMode = 'evidence-v2',
    [ValidateSet('single-source', 'multi-source')]
    [string] $SourceMode = 'single-source',
    [decimal] $MaxBudgetUsd = 0.10,
    [switch] $DryRun
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Require-EnvironmentVariable([string] $Name) {
    $value = [Environment]::GetEnvironmentVariable($Name)
    if ([string]::IsNullOrWhiteSpace($value)) {
        throw "Required environment variable is missing: $Name"
    }
    return $value
}

$root = if ([string]::IsNullOrWhiteSpace($CheckoutRoot)) {
    (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
}
else {
    (Resolve-Path -LiteralPath $CheckoutRoot).Path
}
$revisionCommit = (& git -C $root rev-parse HEAD 2>$null)
if ($LASTEXITCODE -ne 0 -or $revisionCommit -notmatch '^[0-9a-fA-F]{40}$') {
    throw 'CheckoutRoot must identify a Git checkout with a valid HEAD commit.'
}
$revisionCommit = $revisionCommit.ToLowerInvariant()
$dotEnvPath = if ([string]::IsNullOrWhiteSpace($ConfigurationEnvPath)) {
    Join-Path $root '.env'
}
else {
    (Resolve-Path -LiteralPath $ConfigurationEnvPath).Path
}

function Test-DotEnvKey([string] $Name) {
    $path = $dotEnvPath
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return $false }
    $normalizedName = $Name.Replace('__', ':')
    foreach ($line in Get-Content -LiteralPath $path) {
        $candidate = $line.Trim()
        if ($candidate.StartsWith('#') -or $candidate -notmatch '=') { continue }
        $key = $candidate.Substring(0, $candidate.IndexOf('=')).Trim().Replace('__', ':')
        if ($key -eq $normalizedName) {
            return -not [string]::IsNullOrWhiteSpace($candidate.Substring($candidate.IndexOf('=') + 1).Trim())
        }
    }
    return $false
}

function Require-ConfiguredValue([string] $Name) {
    $value = [Environment]::GetEnvironmentVariable($Name)
    if (-not [string]::IsNullOrWhiteSpace($value)) { return $value }
    if (Test-DotEnvKey $Name) { return '<configured in .env>' }
    throw "Required configuration is missing: $Name"
}

function Get-ProcessTreeIds([int] $RootId) {
    $all = @(Get-CimInstance Win32_Process | Select-Object ProcessId, ParentProcessId)
    $ids = [Collections.Generic.HashSet[int]]::new()
    $null = $ids.Add($RootId)
    $changed = $true
    while ($changed) {
        $changed = $false
        foreach ($process in $all) {
            if ($ids.Contains([int]$process.ParentProcessId) -and $ids.Add([int]$process.ProcessId)) {
                $changed = $true
            }
        }
    }
    return @($ids)
}

function Get-TreeMetrics([int] $RootId, [hashtable] $CpuByProcessId) {
    [long] $workingSet = 0
    [double] $cpuSeconds = 0
    foreach ($id in (Get-ProcessTreeIds $RootId)) {
        try {
            $process = Get-Process -Id $id -ErrorAction Stop
            $workingSet += [long]$process.WorkingSet64
            $currentCpu = [double]$process.CPU
            $CpuByProcessId[$id] = [Math]::Max([double]($CpuByProcessId[$id]), $currentCpu)
        }
        catch {
            # Процесс может завершиться между снимком дерева и Get-Process.
            # Потеря одного дочернего процесса не должна прерывать приёмку.
        }
    }
    foreach ($value in $CpuByProcessId.Values) { $cpuSeconds += [double]$value }
    return [pscustomobject]@{ WorkingSetBytes = $workingSet; CpuSeconds = $cpuSeconds }
}

function Get-DirectoryBytes([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return [long]0 }
    $sum = Get-ChildItem -LiteralPath $Path -File -Recurse -ErrorAction SilentlyContinue |
        Measure-Object -Property Length -Sum
    return [long]($sum.Sum | ForEach-Object { if ($null -eq $_) { 0 } else { $_ } })
}

if ($TimeoutSeconds -le 0) { throw 'TimeoutSeconds must be positive.' }
if ($MaxBudgetUsd -le 0) { throw 'MaxBudgetUsd must be positive.' }
if ($MaxBudgetUsd -gt 0.10) { throw 'MaxBudgetUsd cannot exceed the approved 0.10 USD per Job.' }
if ([IO.Path]::IsPathRooted($DataRootName) -or $DataRootName -in @('.', '..') -or $DataRootName.Contains([IO.Path]::DirectorySeparatorChar) -or $DataRootName.Contains([IO.Path]::AltDirectorySeparatorChar)) {
    throw 'DataRootName must be a single relative directory name.'
}
if ($EvidenceMode -eq 'legacy-sqlite' -and $SourceMode -ne 'single-source') {
    throw 'The legacy baseline supports only single-source acceptance.'
}

function Import-DotEnv([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return }
    foreach ($line in Get-Content -LiteralPath $Path) {
        $candidate = $line.Trim()
        if ($candidate.StartsWith('#') -or $candidate -notmatch '=') { continue }
        if ($candidate.StartsWith('export ', [StringComparison]::OrdinalIgnoreCase)) {
            $candidate = $candidate.Substring(7).TrimStart()
        }
        $separator = $candidate.IndexOf('=')
        if ($separator -le 0) { continue }
        $name = $candidate.Substring(0, $separator).Trim().Replace(':', '__')
        $value = $candidate.Substring($separator + 1).Trim()
        if ($value.Length -ge 2 -and (($value[0] -eq '"' -and $value[$value.Length - 1] -eq '"') -or ($value[0] -eq "'" -and $value[$value.Length - 1] -eq "'"))) {
            $value = $value.Substring(1, $value.Length - 2)
        }
        if (-not [string]::IsNullOrWhiteSpace($name) -and [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name))) {
            [Environment]::SetEnvironmentVariable($name, $value)
        }
    }
}
$budgetText = $MaxBudgetUsd.ToString([Globalization.CultureInfo]::InvariantCulture)

$report = if ([IO.Path]::IsPathRooted($ReportPath)) { [IO.Path]::GetFullPath($ReportPath) } else { [IO.Path]::GetFullPath((Join-Path $root $ReportPath)) }
$reportParent = Split-Path -Parent $report
$null = New-Item -ItemType Directory -Force -Path $reportParent
$evidencePath = [IO.Path]::ChangeExtension($report, '.evidence.json')
$planPath = [IO.Path]::ChangeExtension($report, '.plan.json')

if ($DryRun) {
    $dryRunResult = [ordered]@{
        schemaVersion = 2
        dryRun = $true
        flowLabel = $FlowLabel
        evidenceMode = $EvidenceMode
        revisionCommit = $revisionCommit
        dataRootName = $DataRootName
        sourceMode = $SourceMode
        maxBudgetUsd = $MaxBudgetUsd
        timeoutSeconds = $TimeoutSeconds
        reportPathConfigured = $true
        note = 'No host, network, paid API or Telegram operation was started.'
    }
    [IO.File]::WriteAllText($report, ($dryRunResult | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
    Write-Host "Dry-run report written to $report"
    exit 0
}

function Stop-ProcessTree([int] $RootId) {
    $ids = @(Get-ProcessTreeIds $RootId)
    [array]::Reverse($ids)
    foreach ($id in $ids) {
        Stop-Process -Id $id -Force -ErrorAction SilentlyContinue
    }
}

Import-DotEnv $dotEnvPath
$null = Require-ConfiguredValue 'Telegram__BotToken'
$null = Require-ConfiguredValue 'Telegram__AllowedUserId'
$null = Require-ConfiguredValue 'AiApi__Provider'
$null = Require-ConfiguredValue 'AiApi__ApiKey'
$null = Require-ConfiguredValue 'AiApi__Model'
$pythonPath = Require-EnvironmentVariable 'Whisper__PythonPath'
$modelPath = Require-EnvironmentVariable 'WHISPER_MODEL_PATH'

if (-not (Test-Path -LiteralPath $pythonPath -PathType Leaf)) { throw "Whisper Python executable was not found." }
if (-not (Test-Path -LiteralPath $modelPath -PathType Container)) { throw "Whisper model directory was not found." }

$stdoutPath = [IO.Path]::ChangeExtension($report, '.host.out.log')
$stderrPath = [IO.Path]::ChangeExtension($report, '.host.err.log')
Remove-Item -LiteralPath $stdoutPath, $stderrPath, $evidencePath -Force -ErrorAction SilentlyContinue
$dataRoot = Join-Path $root $DataRootName
$databasePath = Join-Path $dataRoot 'jobs.sqlite'
$startedAt = [DateTimeOffset]::UtcNow
$start = [Diagnostics.Stopwatch]::StartNew()
$peakWorkingSet = [long]0
$cpuTimeSeconds = [double]0
$cpuByProcessId = @{}
$exitCode = 1
$resultReason = 'host-failed'
$jobId = $null
$process = $null
$previousJobLimit = [Environment]::GetEnvironmentVariable('Planning__JobLimitUsd')
$previousDataRoot = [Environment]::GetEnvironmentVariable('Storage__DataRoot')

try {
    [Environment]::SetEnvironmentVariable('Planning__JobLimitUsd', $budgetText)
    [Environment]::SetEnvironmentVariable('Storage__DataRoot', $DataRootName)
    $process = Start-Process -FilePath 'dotnet' -ArgumentList @('run', '--project', 'src/VideoFactory.Bot', '--no-launch-profile') -WorkingDirectory $root -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath -PassThru
    $sourceInstruction = if ($SourceMode -eq 'single-source') { 'one video' } else { 'at least two videos' }
    $completionInstruction = if ($EvidenceMode -eq 'legacy-sqlite') { '' } else { ', then use /done' }
    Write-Host "Host started. Send $sourceInstruction and a non-empty instruction from the configured Telegram account$completionInstruction."
    Write-Host "The runner stops after $TimeoutSeconds seconds or when you press Ctrl+C."

    while (-not $process.HasExited -and $start.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        Start-Sleep -Seconds 1
        $metrics = Get-TreeMetrics $process.Id $cpuByProcessId
        $peakWorkingSet = [Math]::Max($peakWorkingSet, $metrics.WorkingSetBytes)
        $cpuTimeSeconds = [Math]::Max($cpuTimeSeconds, $metrics.CpuSeconds)

        if ($null -eq $jobId) {
            $jobsRoot = Join-Path $dataRoot 'jobs'
            if (Test-Path -LiteralPath $jobsRoot -PathType Container) {
                $candidates = @(Get-ChildItem -LiteralPath $jobsRoot -Directory | Where-Object {
                    $parsed = [Guid]::Empty
                    [Guid]::TryParse($_.Name, [ref]$parsed) -and $_.CreationTimeUtc -ge $startedAt.UtcDateTime
                })
                if ($candidates.Count -gt 1) {
                    $resultReason = 'multiple-jobs-created-since-start'
                    break
                }
                if ($candidates.Count -eq 1) {
                    $jobId = $candidates[0].Name
                    Write-Host "Tracking Job $jobId."
                }
            }
        }

        if ($null -ne $jobId) {
            if ($EvidenceMode -eq 'evidence-v2') {
                & dotnet run --project (Join-Path $root 'src/VideoFactory.Bot') --no-launch-profile --no-build -- `
                    acceptance-evidence "--job=$jobId" "--output=$evidencePath" 1>$null 2>$null
                $evidenceExitCode = $LASTEXITCODE
                if ($evidenceExitCode -eq 0) {
                    $evidence = Get-Content -Raw -LiteralPath $evidencePath | ConvertFrom-Json
                    if ($evidence.schemaVersion -ne 2) {
                        $exitCode = 1
                        $resultReason = 'evidence-version-mismatch'
                    }
                    elseif ($evidence.sourceMode -ne $SourceMode) {
                        $exitCode = 1
                        $resultReason = 'source-mode-mismatch'
                    }
                    elseif ($null -eq $evidence.actualCostUsd -or [decimal]$evidence.actualCostUsd -gt $MaxBudgetUsd) {
                        $exitCode = 1
                        $resultReason = 'budget-evidence-failed'
                    }
                    else {
                        $exitCode = 0
                        $resultReason = 'passed'
                    }
                    break
                }
                if ($evidenceExitCode -eq 1) {
                    $exitCode = 1
                    $resultReason = 'evidence-failed'
                    break
                }
                if ($evidenceExitCode -ne 3) {
                    $exitCode = 2
                    $resultReason = 'evidence-command-error'
                    break
                }
            }
            else {
                if (-not (Test-Path -LiteralPath $databasePath -PathType Leaf)) { continue }
                $legacyState = (& sqlite3 -noheader $databasePath "SELECT j.status || '|' || (SELECT COUNT(*) FROM delivery_receipts d WHERE d.job_id = j.job_id AND d.status = 'succeeded') || '|' || (SELECT COUNT(*) FROM artifacts a WHERE a.job_id = j.job_id AND a.artifact_type = 'final-mp4') FROM jobs j WHERE j.job_id = '$jobId';").Trim()
                if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($legacyState)) { continue }
                $legacyParts = $legacyState.Split('|')
                if ($legacyParts[0] -in @('4', '5')) {
                    $exitCode = 1
                    $resultReason = 'legacy-job-failed'
                    break
                }
                if ($legacyParts[0] -eq '3' -and $legacyParts[1] -eq '1' -and $legacyParts[2] -eq '1') {
                    $exitCode = 0
                    $resultReason = 'passed'
                    break
                }
            }
        }
    }

    if ($start.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
        $exitCode = 1
        $resultReason = 'timeout'
    }
    elseif ($process.HasExited -and $resultReason -eq 'host-failed') {
        $process.WaitForExit()
        $process.Refresh()
        $exitCode = if ($process.ExitCode -eq 0) { 1 } else { $process.ExitCode }
    }
}
finally {
    $start.Stop()
    if ($null -ne $process -and -not $process.HasExited) {
        Stop-ProcessTree $process.Id
    }
    [Environment]::SetEnvironmentVariable('Planning__JobLimitUsd', $previousJobLimit)
    [Environment]::SetEnvironmentVariable('Storage__DataRoot', $previousDataRoot)
    $finishedAt = [DateTimeOffset]::UtcNow
    $reportedActualCostUsd = $null
    if (Test-Path -LiteralPath $evidencePath -PathType Leaf) {
        $savedEvidence = Get-Content -Raw -LiteralPath $evidencePath | ConvertFrom-Json
        if ($savedEvidence.PSObject.Properties.Name -contains 'actualCostUsd') {
            $reportedActualCostUsd = $savedEvidence.actualCostUsd
        }
    }
    elseif ($null -ne $jobId -and (Test-Path -LiteralPath $databasePath -PathType Leaf)) {
        $costText = (& sqlite3 -noheader $databasePath "SELECT COALESCE(SUM(CAST(actual_cost_usd AS REAL)), 0) FROM planning_attempts WHERE job_id = '$jobId' AND actual_cost_usd IS NOT NULL;").Trim()
        if ($LASTEXITCODE -eq 0 -and $costText -match '^\d+(\.\d+)?$') {
            $reportedActualCostUsd = [decimal]::Parse($costText, [Globalization.CultureInfo]::InvariantCulture)
        }
    }
    $finalPath = $null
    $finalHash = $null
    $finalSizeBytes = $null
    if ($null -ne $jobId -and (Test-Path -LiteralPath $databasePath -PathType Leaf)) {
        $relativeFinalPath = (& sqlite3 -noheader $databasePath "SELECT relative_path FROM artifacts WHERE job_id = '$jobId' AND artifact_type = 'final-mp4' ORDER BY created_at DESC LIMIT 1;").Trim()
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($relativeFinalPath)) {
            $candidateFinalPath = [IO.Path]::GetFullPath((Join-Path $root $relativeFinalPath))
            if ($candidateFinalPath.StartsWith(([IO.Path]::GetFullPath($root) + [IO.Path]::DirectorySeparatorChar), [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $candidateFinalPath -PathType Leaf)) {
                $finalPath = $candidateFinalPath
                $finalHash = (Get-FileHash -LiteralPath $finalPath -Algorithm SHA256).Hash.ToLowerInvariant()
                $finalSizeBytes = (Get-Item -LiteralPath $finalPath).Length
            }
        }
        $planJson = (& sqlite3 -noheader $databasePath "SELECT plan_json FROM edit_plan_revisions WHERE job_id = '$jobId' ORDER BY created_at DESC LIMIT 1;") -join [Environment]::NewLine
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($planJson)) {
            [IO.File]::WriteAllText($planPath, $planJson, [Text.UTF8Encoding]::new($false))
        }
    }
    $jobDirectory = if ($null -eq $jobId) { $null } else { Join-Path $dataRoot "jobs/$jobId" }
    $result = [ordered]@{
        schemaVersion = 2
        flowLabel = $FlowLabel
        evidenceMode = $EvidenceMode
        revisionCommit = $revisionCommit
        dataRootName = $DataRootName
        startedAtUtc = $startedAt
        finishedAtUtc = $finishedAt
        elapsedSeconds = [Math]::Round($start.Elapsed.TotalSeconds, 3)
        exitCode = $exitCode
        result = $resultReason
        jobId = $jobId
        sourceMode = $SourceMode
        maxBudgetUsd = $MaxBudgetUsd
        actualCostUsd = $reportedActualCostUsd
        cpuTimeSeconds = [Math]::Round($cpuTimeSeconds, 3)
        peakRamBytes = $peakWorkingSet
        diskDeltaBytes = if ($null -eq $jobDirectory) { [long]0 } else { [long](Get-DirectoryBytes $jobDirectory) }
        evidenceReport = if (Test-Path -LiteralPath $evidencePath -PathType Leaf) { [IO.Path]::GetFileName($evidencePath) } else { $null }
        planReport = if (Test-Path -LiteralPath $planPath -PathType Leaf) { [IO.Path]::GetFileName($planPath) } else { $null }
        finalMp4 = if ($null -eq $finalPath) { $null } else { [ordered]@{ path = $finalPath; sha256 = $finalHash; sizeBytes = $finalSizeBytes } }
        environment = [ordered]@{
            dotnet = (& dotnet --version)
            node = (& node --version)
            ffmpeg = ((& ffmpeg -version)[0])
            ffprobe = ((& ffprobe -version)[0])
            whisperPython = [IO.Path]::GetFileName($pythonPath)
            whisperModelDirectory = [IO.Path]::GetFileName($modelPath.TrimEnd('\', '/'))
        }
        note = 'This report contains no tokens, API keys, comments, media contents or Telegram file identifiers.'
    }
    [IO.File]::WriteAllText($report, ($result | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    Write-Host "Acceptance metrics written to $report"
    Write-Host "Host logs written to $stdoutPath and $stderrPath"
}

exit $exitCode
