param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '..\data\mimic-windows-spike\fixtures')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$null = Get-Command ffmpeg, ffprobe -ErrorAction Stop
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) {
    throw "Output directory already exists; choose a new directory to preserve the previous revision: $output"
}
$null = [IO.Directory]::CreateDirectory($output)
$utf8 = New-Object Text.UTF8Encoding($false)
$groundTruthSource = Join-Path $PSScriptRoot '..\tests\scripts\fixtures\mimic-0.4.0-windows-ground-truth.json'
$groundTruth = [IO.File]::ReadAllText($groundTruthSource, $utf8) | ConvertFrom-Json

$hardCuts = Join-Path $output 'hard-cuts-motion.mp4'
$hardCutsVideo = "[0:v]crop=360:640:x='60+30*t':y=80[v0];" +
    "[1:v]zoompan=z='min(zoom+0.003,1.18)':x='iw/2-(iw/zoom/2)':y='ih/2-(ih/zoom/2)':d=1:s=360x640:fps=30[v1];" +
    '[v0][v1][2:v]concat=n=3:v=1:a=0[v]'
& ffmpeg -hide_banner -loglevel error -nostdin -n `
    -f lavfi -i 'testsrc2=s=480x800:r=30:d=2' `
    -f lavfi -i 'testsrc2=s=360x640:r=30:d=2' `
    -f lavfi -i 'smptebars=s=360x640:r=30:d=2' `
    -f lavfi -i 'aevalsrc=if(lt(mod(t\,0.5)\,0.04)\,0.8*sin(2*PI*880*t)\,0):s=48000:d=6' `
    -filter_complex $hardCutsVideo -map '[v]' -map 3:a:0 -c:v libx264 -preset fast -crf 18 -threads 2 `
    -pix_fmt yuv420p -r 30 -fps_mode cfr -c:a aac -ar 48000 -ac 1 -b:a 128k -movflags +faststart $hardCuts
if ($LASTEXITCODE -ne 0) { throw 'Hard-cuts fixture encoding failed.' }

$transitions = Join-Path $output 'transitions-captions.mp4'
$font = 'C\:/Windows/Fonts/arial.ttf'
$transitionVideo = "[0:v]drawtext=fontfile='$font':text='FIRST':fontcolor=white:fontsize=48:x=(w-text_w)/2:y=120[v0];" +
    "[1:v]drawtext=fontfile='$font':text='SECOND':fontcolor=white:fontsize=48:x=(w-text_w)/2:y=280[v1];" +
    "[2:v]drawtext=fontfile='$font':text='THIRD':fontcolor=black:fontsize=48:x=(w-text_w)/2:y=440[v2];" +
    '[v0][v1]xfade=transition=dissolve:duration=0.5:offset=1.5[x1];' +
    '[x1][v2]xfade=transition=wipeleft:duration=0.5:offset=3[v]'
& ffmpeg -hide_banner -loglevel error -nostdin -n `
    -f lavfi -i 'color=c=0xbb3e03:s=360x640:r=30:d=2' `
    -f lavfi -i 'color=c=0x0a9396:s=360x640:r=30:d=2' `
    -f lavfi -i 'color=c=0xe9d8a6:s=360x640:r=30:d=2' `
    -f lavfi -i 'aevalsrc=if(lt(mod(t\,0.5)\,0.04)\,0.8*sin(2*PI*660*t)\,0):s=48000:d=5' `
    -filter_complex $transitionVideo -map '[v]' -map 3:a:0 -t 5 -c:v libx264 -preset fast -crf 18 -threads 2 `
    -pix_fmt yuv420p -r 30 -fps_mode cfr -c:a aac -ar 48000 -ac 1 -b:a 128k -movflags +faststart $transitions
if ($LASTEXITCODE -ne 0) { throw 'Transitions fixture encoding failed.' }

$differentDuration = Join-Path $output 'different-duration.mp4'
& ffmpeg -hide_banner -loglevel error -nostdin -n `
    -f lavfi -i 'smptebars=s=360x640:r=30:d=9' `
    -f lavfi -i 'aevalsrc=if(lt(mod(t\,0.666667)\,0.04)\,0.8*sin(2*PI*550*t)\,0):s=48000:d=9' `
    -map 0:v:0 -map 1:a:0 -c:v libx264 -preset fast -crf 18 -threads 2 -pix_fmt yuv420p -r 30 `
    -fps_mode cfr -c:a aac -ar 48000 -ac 1 -b:a 128k -movflags +faststart $differentDuration
if ($LASTEXITCODE -ne 0) { throw 'Different-duration fixture encoding failed.' }

$records = @()
foreach ($fixture in $groundTruth.fixtures) {
    $path = Join-Path $output $fixture.file
    & ffmpeg -hide_banner -loglevel error -xerror -nostdin -i $path -map 0:v:0 -map 0:a:0 -f null -
    if ($LASTEXITCODE -ne 0) { throw "Full decode failed: $path" }
    $probeText = & ffprobe -v error -show_streams -show_format -of json $path
    if ($LASTEXITCODE -ne 0) { throw "FFprobe failed: $path" }
    $probe = ($probeText -join "`n") | ConvertFrom-Json
    $video = @($probe.streams | Where-Object { $_.codec_type -eq 'video' })[0]
    $records += [ordered]@{
        id = $fixture.id
        file = $fixture.file
        sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        sizeBytes = (Get-Item -LiteralPath $path).Length
        durationSeconds = [double]::Parse([string]$probe.format.duration, [Globalization.CultureInfo]::InvariantCulture)
        width = [int]$video.width
        height = [int]$video.height
        fps = 30
    }
}

$manifest = [ordered]@{
    schemaVersion = 1
    createdAtUtc = [DateTime]::UtcNow.ToString('o')
    provenance = $groundTruth.provenance
    groundTruthSha256 = (Get-FileHash -LiteralPath $groundTruthSource -Algorithm SHA256).Hash.ToLowerInvariant()
    generatorSha256 = (Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash.ToLowerInvariant()
    tools = [ordered]@{
        ffmpeg = (& ffmpeg -version)[0]
        ffprobe = (& ffprobe -version)[0]
        windows = [Environment]::OSVersion.VersionString
    }
    files = $records
}
[IO.File]::WriteAllText((Join-Path $output 'ground-truth.json'), ($groundTruth | ConvertTo-Json -Depth 20), $utf8)
[IO.File]::WriteAllText((Join-Path $output 'manifest.json'), ($manifest | ConvertTo-Json -Depth 20), $utf8)
"Prepared Mimic Windows spike media: $output"
