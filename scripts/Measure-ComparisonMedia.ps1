param(
    [Parameter(Mandatory = $true)]
    [string] $InputPath,
    [Parameter(Mandatory = $true)]
    [string] $PlanPath,
    [Parameter(Mandatory = $true)]
    [string] $OutputPath,
    [switch] $CaptionsPassed,
    [switch] $FocalMarkerPassed
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Convert-ToMicroseconds([double] $Seconds) {
    return [long][Math]::Round($Seconds * 1000000, [MidpointRounding]::AwayFromZero)
}

function Invoke-NativeCommand([string] $FilePath, [string[]] $Arguments) {
    $previousPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $text = (& $FilePath $Arguments 2>&1) -join [Environment]::NewLine
        return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Text = $text }
    }
    finally {
        $ErrorActionPreference = $previousPreference
    }
}

function Read-Intervals([string] $Text, [string] $StartPattern, [string] $EndPattern, [long] $DurationMicroseconds) {
    $events = @()
    foreach ($match in [regex]::Matches($Text, $StartPattern)) {
        $events += [pscustomobject]@{ Position = $match.Index; Kind = 'start'; Seconds = [double]::Parse($match.Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture) }
    }
    foreach ($match in [regex]::Matches($Text, $EndPattern)) {
        $events += [pscustomobject]@{ Position = $match.Index; Kind = 'end'; Seconds = [double]::Parse($match.Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture) }
    }
    $start = $null
    $intervals = @()
    foreach ($event in @($events | Sort-Object Position)) {
        if ($event.Kind -eq 'start') { $start = Convert-ToMicroseconds $event.Seconds }
        elseif ($null -ne $start) {
            $end = Convert-ToMicroseconds $event.Seconds
            if ($end -gt $start) { $intervals += [ordered]@{ startMicroseconds = $start; endMicroseconds = $end } }
            $start = $null
        }
    }
    if ($null -ne $start -and $DurationMicroseconds -gt $start) {
        $intervals += [ordered]@{ startMicroseconds = $start; endMicroseconds = $DurationMicroseconds }
    }
    return @($intervals)
}

function Get-RepeatedSourceIntervals([object] $Plan) {
    $ranges = @()
    foreach ($clip in @($Plan.video.clips)) {
        if ($null -ne $clip.PSObject.Properties['source']) {
            $assetId = [string]$clip.sourceAssetId
            $source = $clip.source
        }
        elseif ($null -ne $clip.PSObject.Properties['mapping']) {
            $originalAssetId = $clip.mapping.originalAssetId
            $assetId = if ($originalAssetId -is [string]) { $originalAssetId } else { [string]$originalAssetId.value }
            $source = $clip.mapping.original
        }
        else { continue }
        $ranges += [pscustomobject]@{
            AssetId = $assetId
            Start = [long]$source.startMicroseconds
            End = [long]$source.endMicroseconds
        }
    }

    $duplicates = [ordered]@{}
    for ($left = 0; $left -lt $ranges.Count; $left++) {
        for ($right = $left + 1; $right -lt $ranges.Count; $right++) {
            if ($ranges[$left].AssetId -ne $ranges[$right].AssetId) { continue }
            $start = [Math]::Max($ranges[$left].Start, $ranges[$right].Start)
            $end = [Math]::Min($ranges[$left].End, $ranges[$right].End)
            if ($end -le $start) { continue }
            $key = "$($ranges[$left].AssetId)|$start|$end"
            $duplicates[$key] = [ordered]@{
                sourceAssetId = $ranges[$left].AssetId
                startMicroseconds = $start
                endMicroseconds = $end
            }
        }
    }
    return @($duplicates.Values)
}

$input = (Resolve-Path -LiteralPath $InputPath).Path
$planFile = (Resolve-Path -LiteralPath $PlanPath).Path
if (-not (Test-Path -LiteralPath $input -PathType Leaf)) { throw 'InputPath must be an existing file.' }
if (-not (Test-Path -LiteralPath $planFile -PathType Leaf)) { throw 'PlanPath must be an existing file.' }
$output = [IO.Path]::GetFullPath($OutputPath)
$outputParent = Split-Path -Parent $output
if (-not (Test-Path -LiteralPath $outputParent -PathType Container)) { throw 'OutputPath parent directory must exist.' }

$probeResult = Invoke-NativeCommand 'ffprobe' @('-v', 'error', '-show_streams', '-show_format', '-of', 'json', $input)
if ($probeResult.ExitCode -ne 0) { throw "FFprobe failed: $($probeResult.Text)" }
$probe = $probeResult.Text | ConvertFrom-Json
$durationSeconds = [double]::Parse([string]$probe.format.duration, [Globalization.CultureInfo]::InvariantCulture)
$durationMicroseconds = Convert-ToMicroseconds $durationSeconds
$videoStream = @($probe.streams | Where-Object codec_type -eq 'video')[0]
$audioStream = @($probe.streams | Where-Object codec_type -eq 'audio')[0]
if ($null -eq $videoStream -or $null -eq $audioStream) { throw 'The comparison output must contain video and audio streams.' }
$frameRateParts = ([string]$videoStream.avg_frame_rate).Split('/')
if ($frameRateParts.Count -ne 2 -or [int]$frameRateParts[0] -le 0 -or [int]$frameRateParts[1] -le 0) {
    throw 'FFprobe did not report a valid average frame rate.'
}

$decodeResult = Invoke-NativeCommand 'ffmpeg' @('-hide_banner', '-loglevel', 'error', '-nostdin', '-i', $input, '-map', '0:v:0', '-map', '0:a?', '-f', 'null', '-')
$decodePassed = $decodeResult.ExitCode -eq 0
if (-not $decodePassed) { throw "Full decode failed: $($decodeResult.Text)" }

$observationResult = Invoke-NativeCommand 'ffmpeg' @('-hide_banner', '-nostdin', '-i', $input, '-vf', 'blackdetect=d=0.2:pix_th=0.10,freezedetect=n=-60dB:d=1', '-af', 'silencedetect=noise=-35dB:d=0.35', '-f', 'null', '-')
if ($observationResult.ExitCode -ne 0) { throw "Media observation failed: $($observationResult.Text)" }
$observationText = $observationResult.Text
$pauseIntervals = Read-Intervals $observationText 'silence_start:\s*([0-9.]+)' 'silence_end:\s*([0-9.]+)' $durationMicroseconds
$frozenIntervals = Read-Intervals $observationText 'freeze_start:\s*([0-9.]+)' 'freeze_end:\s*([0-9.]+)' $durationMicroseconds
$blackIntervals = @()
foreach ($match in [regex]::Matches($observationText, 'black_start:([0-9.]+)\s+black_end:([0-9.]+)')) {
    $blackIntervals += [ordered]@{
        startMicroseconds = Convert-ToMicroseconds ([double]::Parse($match.Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture))
        endMicroseconds = Convert-ToMicroseconds ([double]::Parse($match.Groups[2].Value, [Globalization.CultureInfo]::InvariantCulture))
    }
}

$audioResult = Invoke-NativeCommand 'ffmpeg' @('-hide_banner', '-nostdin', '-i', $input, '-vn', '-af', 'astats=metadata=0:reset=0', '-f', 'null', '-')
if ($audioResult.ExitCode -ne 0) { throw "Audio measurement failed: $($audioResult.Text)" }
$audioText = $audioResult.Text
$rmsMatches = [regex]::Matches($audioText, 'RMS level dB:\s*(-?[0-9.]+)')
$peakMatches = [regex]::Matches($audioText, 'Peak level dB:\s*(-?[0-9.]+)')
if ($rmsMatches.Count -eq 0 -or $peakMatches.Count -eq 0) { throw 'FFmpeg astats did not report finite RMS and peak values.' }
$rms = [double]::Parse($rmsMatches[$rmsMatches.Count - 1].Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture)
$samplePeak = [double]::Parse($peakMatches[$peakMatches.Count - 1].Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture)

$loudnessResult = Invoke-NativeCommand 'ffmpeg' @('-hide_banner', '-nostdin', '-i', $input, '-vn', '-af', 'loudnorm=I=-16:TP=-1:LRA=11:print_format=json', '-f', 'null', '-')
if ($loudnessResult.ExitCode -ne 0) { throw "Loudness measurement failed: $($loudnessResult.Text)" }
$loudnessText = $loudnessResult.Text
$loudnessMatch = [regex]::Match($loudnessText, '(?s)\{\s*"input_i".*?\}')
if (-not $loudnessMatch.Success) { throw 'FFmpeg loudnorm did not report measured values.' }
$loudness = $loudnessMatch.Value | ConvertFrom-Json

$plan = Get-Content -Raw -LiteralPath $planFile | ConvertFrom-Json
$editPlan = if ($null -ne $plan.PSObject.Properties['plan']) { $plan.plan } else { $plan }
$result = [ordered]@{
    checks = [ordered]@{ ffprobe = $true; fullDecode = $decodePassed }
    objective = [ordered]@{
        mediaProfile = [ordered]@{
            container = [string]$probe.format.format_name
            videoCodec = [string]$videoStream.codec_name
            audioCodec = [string]$audioStream.codec_name
            width = [int]$videoStream.width
            height = [int]$videoStream.height
            frameRateNumerator = [int]$frameRateParts[0]
            frameRateDenominator = [int]$frameRateParts[1]
            pixelFormat = [string]$videoStream.pix_fmt
        }
        durationMicroseconds = $durationMicroseconds
        pauseIntervals = @($pauseIntervals)
        repeatedSourceIntervals = @(Get-RepeatedSourceIntervals $editPlan)
        blackIntervals = @($blackIntervals)
        frozenIntervals = @($frozenIntervals)
        captions = [ordered]@{ outcome = if ($CaptionsPassed) { 'Passed' } else { 'Skipped' } }
        focalMarker = [ordered]@{ outcome = if ($FocalMarkerPassed) { 'Passed' } else { 'Skipped' } }
        audio = [ordered]@{
            rmsDecibelsFullScale = $rms
            samplePeakDecibelsFullScale = $samplePeak
            integratedLoudnessLufs = [double]::Parse([string]$loudness.input_i, [Globalization.CultureInfo]::InvariantCulture)
            truePeakDecibelsTruePeak = [double]::Parse([string]$loudness.input_tp, [Globalization.CultureInfo]::InvariantCulture)
        }
    }
}
[IO.File]::WriteAllText($output, ($result | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
