param(
    [string]$Image = 'ai-video-factory:local',
    [switch]$SmokeRender
)

$ErrorActionPreference = 'Stop'

function Invoke-DockerCheck {
    param([string[]]$DockerArguments)
    & docker @DockerArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Container runtime check failed with exit code $LASTEXITCODE."
    }
}

# No credentials, persistent owner volumes, Telegram polling or paid calls are used.
Invoke-DockerCheck -DockerArguments @('run', '--rm', '--network', 'none', '--entrypoint', '/opt/venv/bin/python', $Image,
    '-c', "import os, av, ctranslate2, faster_whisper, numpy, onnxruntime; assert os.getuid() != 0; print('python-runtime.ready')")
Invoke-DockerCheck -DockerArguments @('run', '--rm', '--network', 'none', '--entrypoint', '/opt/venv/bin/python', $Image,
    '/opt/video-factory/scripts/whisper-worker.py', '--help')
Invoke-DockerCheck -DockerArguments @('run', '--rm', '--network', 'none', '--entrypoint', '/usr/local/bin/node', $Image,
    '--input-type=module', '-e', "import {ensureBrowser} from '@remotion/renderer'; await ensureBrowser(); console.log('browser-cache.ready');")
Invoke-DockerCheck -DockerArguments @('run', '--rm', '--network', 'none',
    '-e', 'Telegram__BotToken=123456:diagnostic-placeholder', '-e', 'Telegram__AllowedUserId=1', $Image, 'diagnose')

if ($SmokeRender) {
    # Use the acceptance target: production does not include tsx or test fixtures.
    Invoke-DockerCheck -DockerArguments @('run', '--rm', '--network', 'none', '--cpus', '4', '--memory', '8g',
        '--init', '--pids-limit', '512', '--shm-size', '1g',
        '--tmpfs', '/tmp:size=1073741824,mode=1777',
        '--tmpfs', '/opt/video-factory/render-host/public/render-assets:size=1073741824,uid=1654,gid=1654,mode=0700',
        '--entrypoint', '/opt/venv/bin/python', $Image, '/opt/video-factory/scripts/measure-container-render.py')
}
